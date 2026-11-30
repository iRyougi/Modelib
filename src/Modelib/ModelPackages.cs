using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Runs;

namespace Modelib;

/// <summary>A model package found among the loaded mods.</summary>
public sealed record ModelibModelInfo(
    string Id, string Name, string Version, IReadOnlyList<string> Roles, IReadOnlyList<string>? Characters,
    string? Description, string Directory, bool Running);

/// <summary>
/// Model packages: an ordinary mod whose manifest carries a <c>"modelib_model"</c> object
/// (<c>{"id", "name", "version", "roles": ["play", "advise"], "command": [program, args... with {port} {host}],
/// "characters"?, "catalog"?, "description"?}</c>; the older <c>"role": "play"</c> is still read). The game ignores the
/// extra field. (A separate .json would not do: the game reads every .json in a mod folder as a manifest.)
/// <para>Installing and enabling a package only makes the model available; nothing runs until something needs it.
/// "advise": started when a mod calls ModelibApi.RequestAdvice and no advisor is connected. "play": only when asked —
/// ModelibApi.RequestPlay (e.g. the Modelib.Autoplay mod) or the config file's <c>model</c> (one id, or a character →
/// id map) — and the runner then takes over only runs with a pending play request. One process serves all the roles
/// its package lists. The package's optional <c>catalog</c> (a folder inside it) is used when no AlphaDefect catalog is
/// configured, so players need no setup. Programs run with the trust of an installed mod; in competition mode only
/// programs whose sha256 is listed in MODELIB_MODEL_SHA256 start. Children die with the game (Windows job object).</para>
/// </summary>
internal static class ModelPackages
{
    private sealed record Package(
        string Id, string Name, string Version, string[] Roles, string[] Command, string[]? Characters,
        string? Description, string Dir, string? Catalog)
    {
        public bool Fits(string? character) =>
            character == null || Characters is not { Length: > 0 } c || c.Contains(character, StringComparer.OrdinalIgnoreCase);
    }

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

    /// <summary>Scans the loaded mods once (after mod loading has finished), in load order.</summary>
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
            Log.Info($"[Modelib] model packages: {string.Join(", ", _packages.Select(p => $"{p.Id}({string.Join("+", p.Roles)})"))}; problems: {Problems.Count}");
            return _packages;
        }
    }

    private static Package Parse(JsonElement r, string dir)
    {
        if (r.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{ManifestKey} 必须是对象");
        string Str(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s : throw new ArgumentException($"缺少字符串字段 {k}");
        string? Opt(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        string[]? Arr(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(e => e.GetString() ?? throw new ArgumentException($"{k} 只能包含字符串")).ToArray() : null;
        string[] roles = Arr("roles") ?? (Opt("role") is { } one ? new[] { one } : throw new ArgumentException("缺少 roles"));
        if (roles.Length == 0 || roles.Any(x => x is not ("play" or "advise")))
            throw new ArgumentException($"roles 只能包含 play、advise，收到 {string.Join(",", roles)}");
        string[] command = Arr("command") is { Length: > 0 } c ? c : throw new ArgumentException("command 必须是非空数组");
        return new Package(Str("id"), Str("name"), Str("version"), roles.Distinct().ToArray(), command, Arr("characters"),
            Opt("description"), dir, Opt("catalog"));
    }

    public static IReadOnlyList<ModelibModelInfo> List()
    {
        var pkgs = Packages();
        lock (Gate)
            return pkgs.Select(p => new ModelibModelInfo(p.Id, p.Name, p.Version, p.Roles, p.Characters, p.Description, p.Dir,
                ByRole.Values.Any(run => run.Package.Id == p.Id && !run.Process.HasExited))).ToList();
    }

    public static string? RunningId(string role)
    {
        lock (Gate)
            return ByRole.TryGetValue(role, out var run) && !run.Process.HasExited ? run.Package.Id : null;
    }

    /// <summary>Starts a package (stopping whatever runs in its roles). Returns null on success, else why not.</summary>
    public static string? Start(string id, string? character = null)
    {
        var pkg = Packages().FirstOrDefault(p => p.Id == id);
        if (pkg == null) return $"没有 id 为 {id} 的模型包";
        if (BridgeServer.Port == 0) return $"Modelib 没能打开本机端口（{BridgeServer.UnrecoverableFault}），模型包连不上";
        if (!pkg.Fits(character))
            return $"模型包 {id} 不适用于角色 {character}（适用：{string.Join("、", pkg.Characters!)}）";
        lock (Gate)
        {
            if (pkg.Roles.All(r => ByRole.TryGetValue(r, out var cur) && cur.Package.Id == id && !cur.Process.HasExited)) return null;
            foreach (var role in pkg.Roles) StopLocked(role);
            if (pkg.Catalog != null && !LiveHooks.CatalogLoaded)
                LiveHooks.TryLoadCatalog(Path.GetFullPath(Path.Combine(pkg.Dir, pkg.Catalog)));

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
            psi.Environment["MODELIB_MODEL_ROLES"] = string.Join(",", pkg.Roles);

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
            var run = new Running { Package = pkg, Process = proc };
            foreach (var role in pkg.Roles) ByRole[role] = run;
            Log.Info($"[Modelib] started model {pkg.Id} ({string.Join("+", pkg.Roles)}): {program} (pid {proc.Id}).");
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
        if (ByRole.Values.Any(r => ReferenceEquals(r, run))) return;  // the same process still serves another role
        try { if (!run.Process.HasExited) run.Process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }  // fail-open: the process exited between the check and the kill; nothing left to stop
        Log.Info($"[Modelib] stopped model {run.Package.Id}.");
    }

    /// <summary>
    /// Makes sure a package serving <paramref name="role"/> runs (main thread): keeps the running one if it fits,
    /// else starts the configured one (config "model" / "advise_model") or the first enabled package that fits.
    /// Returns null when one runs, else why not.
    /// </summary>
    public static string? EnsureRole(string role, string? character)
    {
        string? running = RunningId(role);
        var pkgs = Packages();
        if (running != null && pkgs.First(p => p.Id == running).Fits(character)) return null;
        string? configured = ConfiguredId(role, character);
        var pick = configured != null
            ? pkgs.FirstOrDefault(p => p.Id == configured)
            : pkgs.FirstOrDefault(p => p.Roles.Contains(role) && p.Fits(character));
        if (pick == null)
            return configured != null ? $"配置里的模型 {configured} 不存在" : $"没有启用的模型包能做 {role}{(character != null ? $"（角色 {character}）" : "")}";
        if (!pick.Roles.Contains(role)) return $"模型包 {pick.Id} 不支持 {role}";
        return Start(pick.Id, role == "play" ? character : null);
    }

    private static string? ConfiguredId(string role, string? character)
    {
        if (role == "advise")
            return ModelibConfig.GetRaw("advise_model") is { ValueKind: JsonValueKind.String } a ? a.GetString() : null;
        return ModelibConfig.GetRaw("model") switch
        {
            { ValueKind: JsonValueKind.String } m => m.GetString(),
            { ValueKind: JsonValueKind.Object } map when character != null && map.TryGetProperty(character, out var v) && v.ValueKind == JsonValueKind.String => v.GetString(),
            _ => null,
        };
    }

    // ---- Play requests (main thread) ------------------------------------------------------------------------------

    private const string NextRun = "\0next";
    private static string? _playRequest;     // a run seed, NextRun, or null
    private static int _playRequestId;
    private static readonly HashSet<string> ConfigHandledSeeds = new(StringComparer.Ordinal);

    private static RunState? ActiveRun() =>
        RunManager.Instance.IsInProgress && RunManager.Instance.DebugOnlyGetState() is { IsGameOver: false } s ? s : null;

    /// <summary>Whether the model is asked to play the run in progress (status "play_requested").</summary>
    public static bool PlayRequested => _playRequest != null && _playRequest != NextRun && ActiveRun()?.Rng.StringSeed == _playRequest;

    /// <summary>Incremented on every play request; runners take over a run once per request id.</summary>
    public static int PlayRequestId => _playRequestId;

    /// <summary>Asks the model to play the run in progress, or the next run if none is in progress.</summary>
    public static string? RequestPlay()
    {
        _playRequestId++;
        if (ActiveRun() is not { } state)
        {
            _playRequest = NextRun;
            return null;
        }
        _playRequest = state.Rng.StringSeed;
        string? err = EnsureRole("play", state.Players[0].Character.Id.Entry);
        if (err != null) _playRequest = null;
        return err;
    }

    /// <summary>Withdraws the play request and gives control back to the player now.</summary>
    public static void CancelPlay()
    {
        _playRequest = null;
        _playRequestId++;
        if (LiveRunController.ModelInControl) LiveRunController.ReleaseOnMainThread();
    }

    /// <summary>Every ~30 frames: turns a "next run" request into this run's, and applies the config file's "model".</summary>
    public static void TickOnMainThread()
    {
        if (ActiveRun() is not { } state) return;
        string seed = state.Rng.StringSeed;
        bool configured = ModelibConfig.GetRaw("model") is { ValueKind: JsonValueKind.String or JsonValueKind.Object };
        if (_playRequest == NextRun || (configured && _playRequest != seed && ConfigHandledSeeds.Add(seed)))
            Report(RequestPlay());
    }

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
