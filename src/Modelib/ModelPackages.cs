using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Runs;

namespace Modelib;

/// <summary>A model package found among the loaded mods (decisions D30-D35).</summary>
public sealed record ModelibModelInfo(
    string Id, string Name, string Version, string Role, IReadOnlyList<string>? Characters, string? Description,
    string Directory, bool Running);

/// <summary>
/// Model packages: an ordinary mod whose manifest carries a <c>"modelib_model"</c> object
/// (<c>{"id", "name", "version", "role": "play"|"advise", "command": [program, args... with {port} {host}],
/// "characters"?, "description"?}</c>); the game ignores the extra field. (A separate .json would not do: the game
/// reads every .json in a mod folder as a manifest.) Modelib starts the package's program, which connects back over the loopback
/// protocol like any other client. At most one "play" and one "advise" package run at a time. Selection: the config
/// file's <c>model</c> (one id, or a character → id map applied whenever a run is in progress) and <c>advise_model</c>,
/// or a mod calling ModelibApi.StartModel. Programs run with the trust of an installed mod; in competition mode only
/// programs whose sha256 is listed in MODELIB_MODEL_SHA256 start. Children die with the game (Windows job object).
/// </summary>
internal static class ModelPackages
{
    private sealed record Package(
        string Id, string Name, string Version, string Role, string[] Command, string[]? Characters, string? Description, string Dir);

    private sealed class Running
    {
        public required Package Package;
        public required Process Process;
    }

    public const string ManifestKey = "modelib_model";
    private static readonly object Gate = new();
    private static List<Package>? _packages;
    private static readonly List<string> Problems = new();
    private static readonly Dictionary<string, Running> ByRole = new(StringComparer.Ordinal);
    private static IntPtr _job;

    public static IReadOnlyList<string> LoadProblems { get { lock (Gate) return Problems.ToList(); } }

    /// <summary>Scans the loaded mods once (after mod loading has finished).</summary>
    private static List<Package> Packages()
    {
        lock (Gate)
        {
            if (_packages != null) return _packages;
            _packages = new();
            foreach (var mod in ModManager.Mods)
            {
                if (mod.state != ModLoadState.Loaded || string.IsNullOrEmpty(mod.path) || mod.manifest?.id is not { } modId) continue;
                string dir = Directory.Exists(mod.path) ? mod.path : Path.GetDirectoryName(mod.path) ?? mod.path;
                foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
                {
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(File.ReadAllText(file)); }
                    catch (Exception) { continue; }  // fail-open: not valid JSON, so not a manifest carrying modelib_model; other mods' files are none of our business
                    using (doc)
                    {
                        if (doc.RootElement.ValueKind != JsonValueKind.Object
                            || !doc.RootElement.TryGetProperty("id", out var mid) || mid.ValueKind != JsonValueKind.String || mid.GetString() != modId
                            || !doc.RootElement.TryGetProperty(ManifestKey, out var desc))
                            continue;
                        try
                        {
                            var p = Parse(desc, dir);
                            if (_packages.Any(x => x.Id == p.Id))
                                Problems.Add($"{file}: 模型 id {p.Id} 重复，忽略");
                            else
                                _packages.Add(p);
                        }
                        catch (Exception ex) { Problems.Add($"{file}: {ex.Message}"); }  // fail-open: a broken package is listed in status/hello problems, the others still load
                    }
                }
            }
            Log.Info($"[Modelib] model packages: {string.Join(", ", _packages.Select(p => $"{p.Id}({p.Role})"))}; problems: {Problems.Count}");
            return _packages;
        }
    }

    private static Package Parse(JsonElement r, string dir)
    {
        if (r.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{ManifestKey} 必须是对象");
        string Str(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s : throw new ArgumentException($"缺少字符串字段 {k}");
        string[]? Arr(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(e => e.GetString() ?? throw new ArgumentException($"{k} 只能包含字符串")).ToArray() : null;
        string role = Str("role");
        if (role is not ("play" or "advise")) throw new ArgumentException($"role 只能是 play 或 advise，收到 {role}");
        string[] command = Arr("command") is { Length: > 0 } c ? c : throw new ArgumentException("command 必须是非空数组");
        return new Package(Str("id"), Str("name"), Str("version"), role, command, Arr("characters"),
            r.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null, dir);
    }

    public static IReadOnlyList<ModelibModelInfo> List()
    {
        var pkgs = Packages();
        lock (Gate)
            return pkgs.Select(p => new ModelibModelInfo(p.Id, p.Name, p.Version, p.Role, p.Characters, p.Description, p.Dir,
                ByRole.TryGetValue(p.Role, out var run) && run.Package.Id == p.Id && !run.Process.HasExited)).ToList();
    }

    public static string? RunningId(string role)
    {
        lock (Gate)
            return ByRole.TryGetValue(role, out var run) && !run.Process.HasExited ? run.Package.Id : null;
    }

    /// <summary>Starts a package (replacing the running one of the same role). Returns null on success, else why not.</summary>
    public static string? Start(string id, string? character = null)
    {
        var pkg = Packages().FirstOrDefault(p => p.Id == id);
        if (pkg == null) return $"没有 id 为 {id} 的模型包";
        if (character != null && pkg.Characters is { Length: > 0 } chars && !chars.Contains(character, StringComparer.OrdinalIgnoreCase))
            return $"模型包 {id} 不适用于角色 {character}（适用：{string.Join("、", chars)}）";
        lock (Gate)
        {
            if (ByRole.TryGetValue(pkg.Role, out var cur) && !cur.Process.HasExited)
            {
                if (cur.Package.Id == id) return null;
                StopLocked(pkg.Role);
            }
            string program = pkg.Command[0];
            string local = Path.GetFullPath(Path.Combine(pkg.Dir, program));
            if (File.Exists(local)) program = local;
            if (TestSpeed.Competition)
            {
                if (!File.Exists(local)) return "比赛模式下运行程序必须在模型包目录里";
                string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(local))).ToLowerInvariant();
                var allowed = (Environment.GetEnvironmentVariable("MODELIB_MODEL_SHA256") ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (!allowed.Contains(sha, StringComparer.OrdinalIgnoreCase))
                    return $"比赛模式：运行程序 sha256 {sha} 不在 MODELIB_MODEL_SHA256 白名单里";
            }
            var psi = new ProcessStartInfo(program)
            {
                WorkingDirectory = pkg.Dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string a in pkg.Command.Skip(1))
                psi.ArgumentList.Add(a.Replace("{port}", BridgeServer.Port.ToString()).Replace("{host}", "127.0.0.1"));
            psi.Environment["MODELIB_PORT"] = BridgeServer.Port.ToString();
            psi.Environment["MODELIB_HOST"] = "127.0.0.1";
            psi.Environment["MODELIB_MODEL_ID"] = pkg.Id;
            psi.Environment["MODELIB_MODEL_ROLE"] = pkg.Role;

            string logDir = Path.Combine(ModelibConfig.DataDir, "logs");
            Directory.CreateDirectory(logDir);
            var log = new StreamWriter(Path.Combine(logDir, pkg.Id + ".log"), append: false) { AutoFlush = true };
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
            proc.Exited += (_, _) =>
            {
                int code = proc.ExitCode;
                lock (log) { log.WriteLine($"[Modelib] exited with code {code}"); log.Dispose(); }
                Log.Info($"[Modelib] model {pkg.Id} exited with code {code}.");
                MainThreadDispatcher.EnqueueAsync(0, "model-exited", () =>
                {
                    ModelibApi.RaiseModelExited(pkg.Id, code);
                    return Task.FromResult(true);
                }, isMutating: false);
            };
            if (!proc.Start()) return $"启动 {program} 失败";
            AttachToJob(proc);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            ByRole[pkg.Role] = new Running { Package = pkg, Process = proc };
            Log.Info($"[Modelib] started model {pkg.Id} ({pkg.Role}): {program} (pid {proc.Id}).");
            return null;
        }
    }

    public static void Stop(string id)
    {
        lock (Gate)
            foreach (var role in ByRole.Where(kv => kv.Value.Package.Id == id).Select(kv => kv.Key).ToList())
                StopLocked(role);
    }

    private static void StopLocked(string role)
    {
        if (!ByRole.Remove(role, out var run)) return;
        try { if (!run.Process.HasExited) run.Process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }  // fail-open: the process exited between the check and the kill; nothing left to stop
        Log.Info($"[Modelib] stopped model {run.Package.Id}.");
    }

    // ---- Selection from the config file (main thread, polled) ----------------------------------------------------

    private static bool _startedConfigured;

    /// <summary>Called every ~30 frames: applies config "model" / "advise_model" (decision D32 as extended).</summary>
    public static void ApplyConfigOnMainThread()
    {
        if (!_startedConfigured)
        {
            _startedConfigured = true;
            if (ModelibConfig.GetRaw("advise_model") is { ValueKind: JsonValueKind.String } a)
                Report(Start(a.GetString()!));
            if (ModelibConfig.GetRaw("model") is { ValueKind: JsonValueKind.String } m)
                Report(Start(m.GetString()!));
        }
        if (ModelibConfig.GetRaw("model") is not { ValueKind: JsonValueKind.Object } map) return;
        if (!RunManager.Instance.IsInProgress || RunManager.Instance.DebugOnlyGetState() is not { } state || state.IsGameOver) return;
        string character = state.Players[0].Character.Id.Entry;
        if (!map.TryGetProperty(character, out var want) || want.ValueKind != JsonValueKind.String) return;
        string id = want.GetString()!;
        // At most one start per run (D33: no automatic restart): a package that exits or fails mid-run stays down until the next run.
        string seed = state.Rng.StringSeed;
        if (RunningId("play") == id || !_startedFor.Add((seed, id))) return;
        Report(Start(id, character));
    }

    private static readonly HashSet<(string seed, string id)> _startedFor = new();

    private static void Report(string? error)
    {
        if (error == null) return;
        lock (Gate) Problems.Add(error);
        Log.Error("[Modelib] " + error);
    }

    // ---- Windows job object: children are killed when the game process exits -------------------------------------

    private static void AttachToJob(Process proc)
    {
        if (!OperatingSystem.IsWindows())
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { proc.Kill(entireProcessTree: true); } catch (Exception) { } };  // fail-open: best effort at shutdown, the process may already be gone
            return;
        }
        if (_job == IntPtr.Zero)
        {
            _job = CreateJobObject(IntPtr.Zero, null);
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(_job, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)size))
                    throw new InvalidOperationException($"SetInformationJobObject 失败：{Marshal.GetLastWin32Error()}");
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }
        if (!AssignProcessToJobObject(_job, proc.Handle))
            Log.Error($"[Modelib] AssignProcessToJobObject failed ({Marshal.GetLastWin32Error()}); the model may outlive the game.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
