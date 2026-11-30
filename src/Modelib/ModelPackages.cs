using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Runs;

namespace Modelib;

/// <summary>A model package discovered from user model packs (%APPDATA%/Modelib/models) or loaded mods.</summary>
public sealed record ModelibModelInfo(
    string Id, string Name, string Version, IReadOnlyList<string> Roles, IReadOnlyList<string>? Characters,
    string? Description, string Directory, bool Running,
    string? Runtime = null, string? Weights = null, string? MetaJson = null, string Source = "mod");

/// <summary>A shared model runtime discovered from user runtimes (%APPDATA%/Modelib/runtimes) or loaded mods.</summary>
public sealed record ModelibRuntimeInfo(
    string Id, string Name, string Version, string? Description, string Directory, string Source = "mod");

/// <summary>Optional parameters for <see cref="ModelibApi.RequestPlay(ModelibPlayOptions?)"/>.</summary>
public sealed record ModelibPlayOptions(
    string? ModelId = null,
    IReadOnlyList<string>? Kinds = null,
    bool? AutoGold = null,
    bool? AutoRelics = null);

/// <summary>
/// Model packages and shared runtimes: discovered from both <c>&lt;ApplicationData&gt;/Modelib/models/</c> (pure weight
/// packs, hot-reloadable, no game restart required) and loaded game mods whose manifest carries <c>"modelib_model"</c>
/// or <c>"modelib_runtime"</c>.
/// <para>A model package may either provide its own <c>"command"</c> (self-contained runner) or reference a shared
/// <c>"runtime"</c> id together with <c>"weights"</c> (a lightweight weight-only pack). When a shared runtime is used,
/// Modelib passes its own up-to-date glue scripts via <c>MODELIB_SCRIPTS_DIR</c>, so updating Modelib never requires
/// rebuilding weight packs.</para>
/// </summary>
internal static class ModelPackages
{
    private sealed record RuntimeDef(
        string Id, string Name, string Version, string[] Command, string? Description, string Dir, string Source);

    private sealed record Package(
        string Id, string Name, string Version, string[] Roles, string[]? Command, string? RuntimeId, string? Weights,
        string[]? Characters, string? Description, string Dir, string? Catalog, string? MetaJson, string Source)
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
    public const string RuntimeManifestKey = "modelib_runtime";
    private static readonly object Gate = new();
    private static List<Package>? _packages;
    private static List<RuntimeDef>? _runtimes;
    private static readonly List<string> Problems = new();
    private static readonly Dictionary<string, Running> ByRole = new(StringComparer.Ordinal);
    private static IntPtr _job;

    public static string UserModelsDir => Path.Combine(ModelibConfig.DataDir, "models");
    public static string UserRuntimesDir => Path.Combine(ModelibConfig.DataDir, "runtimes");

    public static string BundledScriptsDir
    {
        get
        {
            string? asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            return string.IsNullOrEmpty(asmDir) ? "" : Path.Combine(asmDir, "scripts");
        }
    }

    public static IReadOnlyList<string> LoadProblems { get { lock (Gate) return Problems.ToList(); } }

    /// <summary>Forces a fresh scan of user directories and loaded mods, then notifies <see cref="ModelibApi.ModelsChanged"/>.</summary>
    public static void Reload()
    {
        lock (Gate)
        {
            _packages = null;
            _runtimes = null;
            Problems.Clear();
        }
        EnsureScanned();
        ModelibApi.RaiseModelsChanged();
    }

    private static void EnsureScanned()
    {
        lock (Gate)
        {
            if (_packages != null && _runtimes != null) return;
            _packages = new();
            _runtimes = new();

            // 1. User directories first so locally imported / updated packs override older Workshop copies of the same id.
            ScanUserDirectory(UserRuntimesDir, isRuntime: true);
            ScanUserDirectory(UserModelsDir, isRuntime: false);

            // 2. Loaded game mods (Workshop or mods/).
            foreach (var mod in ModManager.Mods)
            {
                if (mod.state != ModLoadState.Loaded || string.IsNullOrEmpty(mod.path) || mod.manifest?.id is not { } modId) continue;
                string dir = Directory.Exists(mod.path) ? mod.path : Path.GetDirectoryName(mod.path) ?? mod.path;
                foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
                {
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(File.ReadAllText(file)); }
                    catch (Exception) { continue; }  // fail-open: not valid JSON, so not a manifest carrying modelib_model/runtime
                    using (doc)
                    {
                        if (doc.RootElement.ValueKind != JsonValueKind.Object
                            || !doc.RootElement.TryGetProperty("id", out var mid) || mid.ValueKind != JsonValueKind.String || mid.GetString() != modId)
                            continue;
                        if (doc.RootElement.TryGetProperty(RuntimeManifestKey, out var rtDesc))
                            TryAddRuntime(rtDesc, dir, file, "mod");
                        if (doc.RootElement.TryGetProperty(ManifestKey, out var modelDesc))
                            TryAddPackage(modelDesc, dir, file, "mod");
                    }
                }
            }
            Log.Info($"[Modelib] runtimes: {string.Join(", ", _runtimes.Select(r => $"{r.Id}@{r.Version}"))}; " +
                     $"models: {string.Join(", ", _packages.Select(p => $"{p.Id}({string.Join("+", p.Roles)})"))}; problems: {Problems.Count}");
        }
    }

    private static void ScanUserDirectory(string rootDir, bool isRuntime)
    {
        if (!Directory.Exists(rootDir)) return;
        foreach (string subDir in Directory.EnumerateDirectories(rootDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            string preferred = Path.Combine(subDir, isRuntime ? "runtime.json" : "model.json");
            IEnumerable<string> candidates = File.Exists(preferred)
                ? new[] { preferred }
                : Directory.EnumerateFiles(subDir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

            foreach (string file in candidates)
            {
                JsonDocument doc;
                try { doc = JsonDocument.Parse(File.ReadAllText(file)); }
                catch (Exception ex) { Problems.Add($"{file}: JSON 解析失败：{ex.Message}"); continue; }  // fail-open: broken user pack reported in Problems
                using (doc)
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    string key = isRuntime ? RuntimeManifestKey : ManifestKey;
                    JsonElement desc;
                    if (doc.RootElement.TryGetProperty(key, out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
                        desc = wrapped;
                    else if (Path.GetFileName(file).Equals(isRuntime ? "runtime.json" : "model.json", StringComparison.OrdinalIgnoreCase))
                        desc = doc.RootElement;
                    else
                        continue;

                    if (isRuntime) TryAddRuntime(desc, subDir, file, "user");
                    else TryAddPackage(desc, subDir, file, "user");
                    break;
                }
            }
        }
    }

    private static void TryAddRuntime(JsonElement desc, string dir, string file, string source)
    {
        try
        {
            var r = ParseRuntime(desc, dir, source);
            if (_runtimes!.Any(x => x.Id == r.Id))
            {
                if (source == "mod" && _runtimes!.Any(x => x.Id == r.Id && x.Source == "user")) return; // user override wins quietly
                Problems.Add($"{file}: 运行环境 id {r.Id} 重复，忽略");
            }
            else
            {
                _runtimes!.Add(r);
            }
        }
        catch (Exception ex) { Problems.Add($"{file}: {ex.Message}"); }  // fail-open: broken runtime listed in Problems, others still load
    }

    private static void TryAddPackage(JsonElement desc, string dir, string file, string source)
    {
        try
        {
            var p = ParsePackage(desc, dir, source);
            if (_packages!.Any(x => x.Id == p.Id))
            {
                if (source == "mod" && _packages!.Any(x => x.Id == p.Id && x.Source == "user")) return; // user override wins quietly
                Problems.Add($"{file}: 模型 id {p.Id} 重复，忽略");
            }
            else
            {
                _packages!.Add(p);
            }
        }
        catch (Exception ex) { Problems.Add($"{file}: {ex.Message}"); }  // fail-open: broken package listed in Problems, others still load
    }

    private static List<Package> Packages() { EnsureScanned(); lock (Gate) return _packages!; }
    private static List<RuntimeDef> Runtimes() { EnsureScanned(); lock (Gate) return _runtimes!; }

    private static RuntimeDef ParseRuntime(JsonElement r, string dir, string source)
    {
        if (r.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{RuntimeManifestKey} 必须是对象");
        string Str(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s : throw new ArgumentException($"缺少字符串字段 {k}");
        string? Opt(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        string[]? Arr(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(e => e.GetString() ?? throw new ArgumentException($"{k} 只能包含字符串")).ToArray() : null;
        string[] command = Arr("command") is { Length: > 0 } c ? c : throw new ArgumentException("command 必须是非空数组");
        return new RuntimeDef(Str("id"), Str("name"), Str("version"), command, Opt("description"), dir, source);
    }

    private static Package ParsePackage(JsonElement r, string dir, string source)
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

        string[]? command = Arr("command");
        string? runtimeId = Opt("runtime");
        string? weights = Opt("weights");
        if ((command == null || command.Length == 0) && string.IsNullOrWhiteSpace(runtimeId))
            throw new ArgumentException("必须提供非空 command 或 runtime 字段");

        string? metaJson = r.TryGetProperty("meta", out var metaProp) && metaProp.ValueKind != JsonValueKind.Null
            ? metaProp.GetRawText() : null;

        return new Package(Str("id"), Str("name"), Str("version"), roles.Distinct().ToArray(),
            command is { Length: > 0 } ? command : null, runtimeId, weights,
            Arr("characters"), Opt("description"), dir, Opt("catalog"), metaJson, source);
    }

    /// <summary>
    /// Imports a <c>.modelpack</c> or <c>.zip</c> archive into <see cref="UserModelsDir"/> (or <see cref="UserRuntimesDir"/>
    /// if it carries a runtime manifest), stopping any running copy of the same id and hot-reloading the registry.
    /// </summary>
    public static (bool Ok, string? Id, string? Error) ImportPack(string archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            return (false, null, $"找不到文件：{archivePath}");
        string stageDir = Path.Combine(ModelibConfig.DataDir, "_import_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stageDir);
            string stageFull = Path.GetFullPath(stageDir) + Path.DirectorySeparatorChar;
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                    string dest = Path.GetFullPath(Path.Combine(stageDir, entry.FullName));
                    if (!dest.StartsWith(stageFull, StringComparison.OrdinalIgnoreCase))
                        return (false, null, $"压缩包内包含非法路径：{entry.FullName}");
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, overwrite: true);
                }
            }

            // Unwrap a single top-level directory if the archive was zipped as folder/...
            string contentRoot = stageDir;
            var topFiles = Directory.GetFiles(stageDir);
            var topDirs = Directory.GetDirectories(stageDir);
            if (topFiles.Length == 0 && topDirs.Length == 1)
                contentRoot = topDirs[0];

            // Locate and validate manifest
            string? foundId = null;
            bool isRuntime = false;
            foreach (string file in Directory.EnumerateFiles(contentRoot, "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    if (doc.RootElement.TryGetProperty(ManifestKey, out var m) && m.ValueKind == JsonValueKind.Object)
                    {
                        foundId = ParsePackage(m, contentRoot, "user").Id;
                        isRuntime = false;
                        break;
                    }
                    if (doc.RootElement.TryGetProperty(RuntimeManifestKey, out var rt) && rt.ValueKind == JsonValueKind.Object)
                    {
                        foundId = ParseRuntime(rt, contentRoot, "user").Id;
                        isRuntime = true;
                        break;
                    }
                    string fname = Path.GetFileName(file);
                    if (fname.Equals("model.json", StringComparison.OrdinalIgnoreCase))
                    {
                        foundId = ParsePackage(doc.RootElement, contentRoot, "user").Id;
                        isRuntime = false;
                        break;
                    }
                    if (fname.Equals("runtime.json", StringComparison.OrdinalIgnoreCase))
                    {
                        foundId = ParseRuntime(doc.RootElement, contentRoot, "user").Id;
                        isRuntime = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    return (false, null, $"清单校验失败（{Path.GetFileName(file)}）：{ex.Message}");
                }
            }

            if (string.IsNullOrWhiteSpace(foundId))
                return (false, null, "压缩包里没有找到合法的 model.json / runtime.json 或 modelib_model 清单。");

            string safeFolder = string.Concat(foundId.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));
            if (safeFolder is "." or ".." or "") safeFolder = "pack_" + Guid.NewGuid().ToString("N")[..8];

            if (!isRuntime) Stop(foundId);
            string targetParent = isRuntime ? UserRuntimesDir : UserModelsDir;
            Directory.CreateDirectory(targetParent);
            string targetDir = Path.Combine(targetParent, safeFolder);
            if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
            Directory.Move(contentRoot, targetDir);

            Reload();
            Log.Info($"[Modelib] imported {(isRuntime ? "runtime" : "model")} {foundId} to {targetDir}");
            return (true, foundId, null);
        }
        catch (Exception ex)
        {
            return (false, null, $"导入失败：{ex.Message}");
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); }
            catch (Exception) { }  // fail-open: temp staging cleanup failure must not mask import result
        }
    }

    public static IReadOnlyList<ModelibModelInfo> List()
    {
        var pkgs = Packages();
        lock (Gate)
            return pkgs.Select(p => new ModelibModelInfo(p.Id, p.Name, p.Version, p.Roles, p.Characters, p.Description, p.Dir,
                ByRole.Values.Any(run => run.Package.Id == p.Id && !run.Process.HasExited),
                p.RuntimeId, p.Weights, p.MetaJson, p.Source)).ToList();
    }

    public static IReadOnlyList<ModelibRuntimeInfo> ListRuntimes()
    {
        var rts = Runtimes();
        lock (Gate)
            return rts.Select(r => new ModelibRuntimeInfo(r.Id, r.Name, r.Version, r.Description, r.Dir, r.Source)).ToList();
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

        RuntimeDef? runtime = null;
        if (pkg.Command == null)
        {
            runtime = Runtimes().FirstOrDefault(r => string.Equals(r.Id, pkg.RuntimeId, StringComparison.Ordinal));
            if (runtime == null)
                return $"模型包 {id} 需要共享运行环境 \"{pkg.RuntimeId}\"，请先安装对应的 Runtime 包";
        }

        lock (Gate)
        {
            if (pkg.Roles.All(r => ByRole.TryGetValue(r, out var cur) && cur.Package.Id == id && !cur.Process.HasExited)) return null;
            foreach (var role in pkg.Roles) StopLocked(role);
            if (pkg.Catalog != null && !LiveHooks.CatalogLoaded)
                LiveHooks.TryLoadCatalog(Path.GetFullPath(Path.Combine(pkg.Dir, pkg.Catalog)));

            string[] cmdTemplate = runtime != null ? runtime.Command : pkg.Command!;
            string baseDir = runtime != null ? runtime.Dir : pkg.Dir;
            string program = cmdTemplate[0];
            string local = Path.GetFullPath(Path.Combine(baseDir, program));
            if (File.Exists(local)) program = local;

            string? weightFullPath = null;
            if (!string.IsNullOrWhiteSpace(pkg.Weights))
            {
                weightFullPath = Path.GetFullPath(Path.Combine(pkg.Dir, pkg.Weights));
                if (!File.Exists(weightFullPath))
                    return $"模型包 {id} 缺少权重文件：{pkg.Weights}";
            }

            if (TestSpeed.Competition)
            {
                if (!File.Exists(local)) return "比赛模式下运行程序必须在包目录里";
                string progSha = Sha256File(local);
                var allowed = (Environment.GetEnvironmentVariable("MODELIB_MODEL_SHA256") ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var allowedRt = (Environment.GetEnvironmentVariable("MODELIB_RUNTIME_SHA256") ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (runtime != null)
                {
                    if (!allowedRt.Contains(progSha, StringComparer.OrdinalIgnoreCase) && !allowed.Contains(progSha, StringComparer.OrdinalIgnoreCase))
                        return $"比赛模式：运行环境 sha256 {progSha} 不在 MODELIB_RUNTIME_SHA256 / MODELIB_MODEL_SHA256 白名单里";
                    if (weightFullPath != null)
                    {
                        string wSha = Sha256File(weightFullPath);
                        if (!allowed.Contains(wSha, StringComparer.OrdinalIgnoreCase))
                            return $"比赛模式：权重文件 sha256 {wSha} 不在 MODELIB_MODEL_SHA256 白名单里";
                    }
                }
                else if (!allowed.Contains(progSha, StringComparer.OrdinalIgnoreCase))
                {
                    return $"比赛模式：运行程序 sha256 {progSha} 不在 MODELIB_MODEL_SHA256 白名单里";
                }
            }

            string scriptsDir = BundledScriptsDir;
            var psi = new ProcessStartInfo(program)
            {
                WorkingDirectory = pkg.Dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            bool hasWeightsPlaceholder = false;
            foreach (string a in cmdTemplate.Skip(1))
            {
                if (a.Contains("{weights}", StringComparison.Ordinal)) hasWeightsPlaceholder = true;
                psi.ArgumentList.Add(a
                    .Replace("{port}", BridgeServer.Port.ToString())
                    .Replace("{host}", "127.0.0.1")
                    .Replace("{weights}", weightFullPath ?? "")
                    .Replace("{model_dir}", pkg.Dir)
                    .Replace("{scripts_dir}", scriptsDir));
            }
            if (runtime != null && weightFullPath != null && !hasWeightsPlaceholder)
            {
                psi.ArgumentList.Add("--weights");
                psi.ArgumentList.Add(weightFullPath);
            }

            psi.Environment["MODELIB_PORT"] = BridgeServer.Port.ToString();
            psi.Environment["MODELIB_HOST"] = "127.0.0.1";
            psi.Environment["MODELIB_MODEL_ID"] = pkg.Id;
            psi.Environment["MODELIB_MODEL_ROLES"] = string.Join(",", pkg.Roles);
            psi.Environment["MODELIB_MODEL_DIR"] = pkg.Dir;
            if (weightFullPath != null) psi.Environment["MODELIB_WEIGHTS"] = weightFullPath;
            if (runtime != null) psi.Environment["MODELIB_RUNTIME_DIR"] = runtime.Dir;
            if (!string.IsNullOrEmpty(scriptsDir) && Directory.Exists(scriptsDir))
                psi.Environment["MODELIB_SCRIPTS_DIR"] = scriptsDir;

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
            Log.Info($"[Modelib] started model {pkg.Id} ({string.Join("+", pkg.Roles)}{(runtime != null ? $", runtime={runtime.Id}" : "")}): {program} (pid {proc.Id}).");
            return null;
        }
    }

    private static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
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
    public static string? EnsureRole(string role, string? character, string? preferredModelId = null)
    {
        var pkgs = Packages();
        string? running = RunningId(role);
        if (!string.IsNullOrWhiteSpace(preferredModelId))
        {
            if (running == preferredModelId && pkgs.Any(p => p.Id == running && p.Fits(character))) return null;
            var explicitPick = pkgs.FirstOrDefault(p => p.Id == preferredModelId);
            if (explicitPick == null) return $"指定的模型 {preferredModelId} 不存在";
            if (!explicitPick.Roles.Contains(role)) return $"模型包 {explicitPick.Id} 不支持 {role}";
            return Start(explicitPick.Id, role == "play" ? character : null);
        }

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
    private static ModelibPlayOptions? _playOptions;
    private static readonly HashSet<string> ConfigHandledSeeds = new(StringComparer.Ordinal);

    private static RunState? ActiveRun() =>
        RunManager.Instance.IsInProgress && RunManager.Instance.DebugOnlyGetState() is { IsGameOver: false } s ? s : null;

    /// <summary>Whether the model is asked to play the run in progress (status "play_requested").</summary>
    public static bool PlayRequested => _playRequest != null && _playRequest != NextRun && ActiveRun()?.Rng.StringSeed == _playRequest;

    /// <summary>Incremented on every play request; runners take over a run once per request id.</summary>
    public static int PlayRequestId => _playRequestId;

    /// <summary>Optional scope/flags for the current play request (exposed in status as <c>play_request_options</c>).</summary>
    public static object? PlayRequestOptionsPayload => _playOptions == null ? null : new
    {
        model_id = _playOptions.ModelId,
        kinds = _playOptions.Kinds,
        auto_gold = _playOptions.AutoGold,
        auto_relics = _playOptions.AutoRelics,
    };

    /// <summary>Asks the model to play the run in progress, or the next run if none is in progress.</summary>
    public static string? RequestPlay(ModelibPlayOptions? options = null)
    {
        _playRequestId++;
        _playOptions = options;
        if (ActiveRun() is not { } state)
        {
            _playRequest = NextRun;
            return null;
        }
        _playRequest = state.Rng.StringSeed;
        string? err = EnsureRole("play", state.Players[0].Character.Id.Entry, options?.ModelId);
        if (err != null) { _playRequest = null; _playOptions = null; }
        return err;
    }

    /// <summary>Withdraws the play request and gives control back to the player now.</summary>
    public static void CancelPlay()
    {
        _playRequest = null;
        _playOptions = null;
        _playRequestId++;
        if (LiveRunController.ModelInControl) LiveRunController.ReleaseOnMainThread();
    }

    /// <summary>Every ~30 frames: turns a "next run" request into this run's, and applies the config file's "model".</summary>
    public static void TickOnMainThread()
    {
        if (ActiveRun() is not { } state) return;
        string seed = state.Rng.StringSeed;
        bool configured = ModelibConfig.GetRaw("model") is { ValueKind: JsonValueKind.String or JsonValueKind.Object };
        if (_playRequest == NextRun)
            Report(RequestPlay(_playOptions));
        else if (configured && _playRequest != seed && ConfigHandledSeeds.Add(seed))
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
