using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Runs;
using Modelib.Protocol;

namespace Modelib;

/// <summary>
/// A model package discovered from user weight packs (%APPDATA%/Modelib/models) or loaded mods.
/// Keeps the original 8-parameter constructor and Deconstruct overload for binary compatibility with 0.6/0.7 callers.
/// </summary>
public sealed record ModelibModelInfo
{
    public string Id { get; init; }
    public string Name { get; init; }
    public string Version { get; init; }
    public IReadOnlyList<string> Roles { get; init; }
    public IReadOnlyList<string>? Characters { get; init; }
    public string? Description { get; init; }
    public string Directory { get; init; }
    public bool Running { get; init; }
    public string? Runtime { get; init; }
    public string? Weights { get; init; }
    public string? Entry { get; init; }
    public string? RuntimeWorkshopId { get; init; }
    public string? MetaJson { get; init; }
    public string Source { get; init; }

    public ModelibModelInfo(
        string Id, string Name, string Version, IReadOnlyList<string> Roles, IReadOnlyList<string>? Characters,
        string? Description, string Directory, bool Running)
        : this(Id, Name, Version, Roles, Characters, Description, Directory, Running, null, null, null, "mod", null, null)
    {
    }

    public ModelibModelInfo(
        string Id, string Name, string Version, IReadOnlyList<string> Roles, IReadOnlyList<string>? Characters,
        string? Description, string Directory, bool Running,
        string? Runtime, string? Weights = null, string? MetaJson = null, string Source = "mod",
        string? Entry = null, string? RuntimeWorkshopId = null)
    {
        this.Id = Id;
        this.Name = Name;
        this.Version = Version;
        this.Roles = Roles;
        this.Characters = Characters;
        this.Description = Description;
        this.Directory = Directory;
        this.Running = Running;
        this.Runtime = Runtime;
        this.Weights = Weights;
        this.MetaJson = MetaJson;
        this.Source = Source;
        this.Entry = Entry;
        this.RuntimeWorkshopId = RuntimeWorkshopId;
    }

    public void Deconstruct(
        out string Id, out string Name, out string Version, out IReadOnlyList<string> Roles,
        out IReadOnlyList<string>? Characters, out string? Description, out string Directory, out bool Running)
    {
        Id = this.Id;
        Name = this.Name;
        Version = this.Version;
        Roles = this.Roles;
        Characters = this.Characters;
        Description = this.Description;
        Directory = this.Directory;
        Running = this.Running;
    }
}

/// <summary>A shared model runtime discovered among loaded mods.</summary>
public sealed record ModelibRuntimeInfo(
    string Id, string Name, string Version, string? Description, string Directory);

/// <summary>Optional parameters for <see cref="ModelibApi.RequestPlay(ModelibPlayOptions?)"/>.</summary>
public sealed record ModelibPlayOptions(
    string? ModelId = null,
    IReadOnlyList<string>? Kinds = null,
    bool? AutoGold = null,
    bool? AutoRelics = null);

/// <summary>
/// Model packages and shared runtimes.
/// <para>Trust boundary: executable programs (<c>"command"</c>), script entries (<c>"entry"</c>), and shared
/// <c>"modelib_runtime"</c> mods are loaded ONLY from enabled game mods (<see cref="ModManager.Mods"/>). User directory
/// packs (<c>&lt;ApplicationData&gt;/Modelib/models/</c>) and drag-and-drop <c>.modelpack</c> imports accept pure data
/// weight packs ONLY (<c>"runtime"</c> + <c>"weights"</c>, no executables or scripts).</para>
/// </summary>
internal static class ModelPackages
{
    private sealed class Running
    {
        public required ModelPackValidator.PackageManifest Package;
        public required Process Process;
    }

    public const string ManifestKey = ModelPackValidator.ManifestKey;
    public const string RuntimeManifestKey = ModelPackValidator.RuntimeManifestKey;
    private static readonly object Gate = new();
    private static List<ModelPackValidator.PackageManifest>? _packages;
    private static List<ModelPackValidator.RuntimeManifest>? _runtimes;
    private static readonly List<string> Problems = new();
    private static readonly Dictionary<string, Running> ByRole = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string?> PreferredByRole = new(StringComparer.Ordinal);
    private static IntPtr _job;

    /// <summary>Official Workshop IDs for standard Modelib runtimes (fallback when a model omits runtime_workshop_id).</summary>
    public static readonly Dictionary<string, string> KnownRuntimeWorkshopIds = new(StringComparer.Ordinal)
    {
        ["modelib-onnx"] = "3848566167",
        ["alphadefect-torch"] = "3848566270",
    };

    public static string UserModelsDir => Path.Combine(ModelibConfig.DataDir, "models");

    public static IReadOnlyList<string> LoadProblems { get { lock (Gate) return Problems.ToList(); } }

    public static string? ResolveRuntimeWorkshopId(string? runtimeId, string? explicitWorkshopId)
    {
        if (!string.IsNullOrWhiteSpace(explicitWorkshopId)) return explicitWorkshopId;
        if (!string.IsNullOrWhiteSpace(runtimeId) && KnownRuntimeWorkshopIds.TryGetValue(runtimeId, out string? id)) return id;
        return null;
    }

    public static void SetPreferred(string role, string? modelId)
    {
        if (role is not ("play" or "advise")) throw new ArgumentException($"role 只能是 play 或 advise：{role}");
        lock (Gate)
        {
            if (string.IsNullOrWhiteSpace(modelId)) PreferredByRole.Remove(role);
            else PreferredByRole[role] = modelId;
        }
    }

    public static string? GetPreferred(string role)
    {
        lock (Gate) return PreferredByRole.TryGetValue(role, out var id) ? id : null;
    }

    /// <summary>Forces a fresh scan of the user models directory and loaded mods, then raises <see cref="ModelibApi.ModelsChanged"/>.</summary>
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

            // 1. Pure weight packs in %APPDATA%/Modelib/models (override Workshop copies of the same id).
            ScanUserModelsDirectory(UserModelsDir);

            // 2. Loaded game mods (Workshop or mods/): both shared runtimes and model packages.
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
                            TryAddRuntime(rtDesc, dir, file);
                        if (doc.RootElement.TryGetProperty(ManifestKey, out var modelDesc))
                            TryAddPackage(modelDesc, dir, file, "mod");
                    }
                }
            }
            Log.Info($"[Modelib] runtimes: {string.Join(", ", _runtimes.Select(r => $"{r.Id}@{r.Version}"))}; " +
                     $"models: {string.Join(", ", _packages.Select(p => $"{p.Id}({string.Join("+", p.Roles)})"))}; problems: {Problems.Count}");
        }
    }

    private static void ScanUserModelsDirectory(string rootDir)
    {
        if (!Directory.Exists(rootDir)) return;
        foreach (string subDir in Directory.EnumerateDirectories(rootDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            string preferred = Path.Combine(subDir, "model.json");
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
                    JsonElement desc;
                    if (doc.RootElement.TryGetProperty(ManifestKey, out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
                        desc = wrapped;
                    else if (Path.GetFileName(file).Equals("model.json", StringComparison.OrdinalIgnoreCase))
                        desc = doc.RootElement;
                    else
                        continue;

                    TryAddPackage(desc, subDir, file, "user");
                    break;
                }
            }
        }
    }

    private static void TryAddRuntime(JsonElement desc, string dir, string file)
    {
        try
        {
            var r = ModelPackValidator.ParseRuntime(desc, dir, "mod");
            if (_runtimes!.Any(x => x.Id == r.Id))
                Problems.Add($"{file}: 运行环境 id {r.Id} 重复，忽略");
            else
                _runtimes!.Add(r);
        }
        catch (Exception ex) { Problems.Add($"{file}: {ex.Message}"); }  // fail-open: broken runtime listed in Problems, others still load
    }

    private static void TryAddPackage(JsonElement desc, string dir, string file, string source)
    {
        try
        {
            var p = ModelPackValidator.ParsePackage(desc, dir, source);
            if (_packages!.Any(x => x.Id == p.Id))
            {
                if (source == "mod" && _packages!.Any(x => x.Id == p.Id && x.Source == "user")) return; // user weight pack overrides Workshop copy
                Problems.Add($"{file}: 模型 id {p.Id} 重复，忽略");
            }
            else
            {
                _packages!.Add(p);
            }
        }
        catch (Exception ex) { Problems.Add($"{file}: {ex.Message}"); }  // fail-open: broken package listed in Problems, others still load
    }

    private static List<ModelPackValidator.PackageManifest> Packages() { EnsureScanned(); lock (Gate) return _packages!; }
    private static List<ModelPackValidator.RuntimeManifest> Runtimes() { EnsureScanned(); lock (Gate) return _runtimes!; }

    /// <summary>Synchronous pure-weight <c>.modelpack</c> import (main thread).</summary>
    public static (bool Ok, string? Id, string? Error) ImportPack(string archivePath)
    {
        string stageDir = Path.Combine(ModelibConfig.DataDir, "_import_" + Guid.NewGuid().ToString("N"));
        try
        {
            var staged = ModelPackValidator.StageAndValidateUserArchive(archivePath, stageDir);
            return FinalizeStagedImportOnMainThread(staged);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
        finally
        {
            CleanupStageDir(stageDir);
        }
    }

    /// <summary>
    /// Asynchronous pure-weight <c>.modelpack</c> import: extracts and validates on a background thread so the game never
    /// stutters, then swaps the folder, reloads the registry, and runs <paramref name="onComplete"/> on the main thread.
    /// </summary>
    public static void ImportPackAsync(string archivePath, Action<bool, string?, string?> onComplete)
    {
        string stageDir = Path.Combine(ModelibConfig.DataDir, "_import_" + Guid.NewGuid().ToString("N"));
        _ = Task.Run(() =>
        {
            ModelPackValidator.StagedPack? staged = null;
            string? stageErr = null;
            try
            {
                staged = ModelPackValidator.StageAndValidateUserArchive(archivePath, stageDir);
            }
            catch (Exception ex)
            {
                stageErr = ex.Message;
                CleanupStageDir(stageDir);
            }

            MainThreadDispatcher.EnqueueAsync(0, "import-modelpack", () =>
            {
                try
                {
                    var (ok, id, err) = staged != null ? FinalizeStagedImportOnMainThread(staged) : (false, (string?)null, stageErr);
                    try { onComplete(ok, id, err); }
                    catch (Exception cbEx) { Log.Error($"[Modelib] ImportModelPackAsync callback threw: {cbEx}"); }  // fail-open: subscriber exception logged
                }
                finally
                {
                    if (staged != null) CleanupStageDir(stageDir);
                }
                return Task.FromResult(true);
            }, isMutating: false);
        });
    }

    private static (bool Ok, string? Id, string? Error) FinalizeStagedImportOnMainThread(ModelPackValidator.StagedPack staged)
    {
        try
        {
            Stop(staged.Id);
            string targetDir = ModelPackValidator.CommitStagedPack(staged, UserModelsDir);
            Reload();
            Log.Info($"[Modelib] imported weight pack {staged.Id} to {targetDir}");
            return (true, staged.Id, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    private static void CleanupStageDir(string stageDir)
    {
        try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); }
        catch (Exception) { }  // fail-open: temp staging cleanup failure must not mask import result
    }

    public static IReadOnlyList<ModelibModelInfo> List()
    {
        var pkgs = Packages();
        lock (Gate)
            return pkgs.Select(p => new ModelibModelInfo(
                p.Id, p.Name, p.Version, p.Roles, p.Characters, p.Description, p.Dir,
                ByRole.Values.Any(run => run.Package.Id == p.Id && !run.Process.HasExited),
                p.RuntimeId, p.Weights, p.MetaJson, p.Source, p.Entry,
                ResolveRuntimeWorkshopId(p.RuntimeId, p.RuntimeWorkshopId))).ToList();
    }

    public static IReadOnlyList<ModelibRuntimeInfo> ListRuntimes()
    {
        var rts = Runtimes();
        lock (Gate)
            return rts.Select(r => new ModelibRuntimeInfo(r.Id, r.Name, r.Version, r.Description, r.Dir)).ToList();
    }

    public static string? RunningId(string role)
    {
        lock (Gate)
            return ByRole.TryGetValue(role, out var run) && !run.Process.HasExited ? run.Package.Id : null;
    }

    /// <summary>
    /// Starts a package. When <paramref name="onlyRole"/> is given, validates that the package supports that role and
    /// isolates replacement to that role whenever another role is occupied by a different running model (so asking a
    /// specific model for advice never kills a running <c>play</c> model).
    /// </summary>
    public static string? Start(string id, string? character = null, string? onlyRole = null)
    {
        var pkg = Packages().FirstOrDefault(p => p.Id == id);
        if (pkg == null) return $"没有 id 为 {id} 的模型包";
        if (onlyRole != null && !pkg.Roles.Contains(onlyRole))
            return $"模型包 {id} 不支持 {onlyRole}";
        if (BridgeServer.Port == 0) return $"Modelib 没能打开本机端口（{BridgeServer.UnrecoverableFault}），模型包连不上";
        if (!pkg.Fits(character))
            return $"模型包 {id} 不适用于角色 {character}（适用：{string.Join("、", pkg.Characters!)}）";

        ModelPackValidator.RuntimeManifest? runtime = null;
        if (pkg.Command == null && pkg.Commands == null)
        {
            runtime = Runtimes().FirstOrDefault(r => string.Equals(r.Id, pkg.RuntimeId, StringComparison.Ordinal));
            if (runtime == null)
            {
                string? wsId = ResolveRuntimeWorkshopId(pkg.RuntimeId, pkg.RuntimeWorkshopId);
                string where = wsId != null
                    ? $"（请在 Steam 创意工坊订阅运行环境，物品 ID：{wsId}，或按 F9 一键打开订阅页）"
                    : "（请在 Steam 创意工坊订阅对应的 Runtime 前置 mod 并启用）";
                return $"模型包 {id} 缺少共享运行环境 \"{pkg.RuntimeId}\"{where}";
            }
        }

        bool detachOldAdvisor = false;
        lock (Gate)
        {
            string[] rolesToBind;
            if (onlyRole != null)
            {
                if (ByRole.TryGetValue(onlyRole, out var existing) && existing.Package.Id == id && !existing.Process.HasExited)
                    return null;
                bool otherRoleBusy = pkg.Roles.Any(r => r != onlyRole && ByRole.TryGetValue(r, out var other) && !other.Process.HasExited && other.Package.Id != id);
                rolesToBind = otherRoleBusy ? new[] { onlyRole } : pkg.Roles;
            }
            else
            {
                if (pkg.Roles.All(r => ByRole.TryGetValue(r, out var cur) && cur.Package.Id == id && !cur.Process.HasExited))
                    return null;
                rolesToBind = pkg.Roles;
            }

            string? weightFullPath = null;
            if (!string.IsNullOrWhiteSpace(pkg.Weights))
            {
                try { weightFullPath = ModelPackValidator.ResolveContainedPath(pkg.Dir, pkg.Weights, "weights"); }
                catch (Exception ex) { return $"模型包 {id} 权重路径非法：{ex.Message}"; }
                if (!File.Exists(weightFullPath))
                    return $"模型包 {id} 缺少权重文件：{pkg.Weights}";
            }

            string? entryFullPath = null;
            if (!string.IsNullOrWhiteSpace(pkg.Entry))
            {
                try { entryFullPath = ModelPackValidator.ResolveContainedPath(pkg.Dir, pkg.Entry, "entry"); }
                catch (Exception ex) { return $"模型包 {id} 入口脚本路径非法：{ex.Message}"; }
                if (!File.Exists(entryFullPath))
                    return $"模型包 {id} 缺少入口脚本：{pkg.Entry}";
            }

            string? catalogFullPath = null;
            if (!string.IsNullOrWhiteSpace(pkg.Catalog))
            {
                try { catalogFullPath = ModelPackValidator.ResolveContainedPath(pkg.Dir, pkg.Catalog, "catalog"); }
                catch (Exception ex) { return $"模型包 {id} catalog 路径非法：{ex.Message}"; }
            }

            string platform = ModelPackValidator.CurrentPlatformKey();
            string[] cmdTemplate;
            try
            {
                cmdTemplate = runtime != null
                    ? ModelPackValidator.ResolveCommandForPlatform(runtime.Commands, runtime.Command, platform, $"运行环境 {runtime.Id}")
                    : ModelPackValidator.ResolveCommandForPlatform(pkg.Commands, pkg.Command, platform, $"模型包 {pkg.Id}");
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
            string baseDir = runtime != null ? runtime.Dir : pkg.Dir;
            string program = cmdTemplate[0];
            string local = Path.GetFullPath(Path.Combine(baseDir, program));
            if (File.Exists(local))
            {
                program = local;
                EnsureUnixExecutable(local);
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
                    if (entryFullPath != null)
                    {
                        string eSha = Sha256File(entryFullPath);
                        if (!allowed.Contains(eSha, StringComparer.OrdinalIgnoreCase))
                            return $"比赛模式：入口脚本 sha256 {eSha} 不在 MODELIB_MODEL_SHA256 白名单里";
                    }
                }
                else if (!allowed.Contains(progSha, StringComparer.OrdinalIgnoreCase))
                {
                    return $"比赛模式：运行程序 sha256 {progSha} 不在 MODELIB_MODEL_SHA256 白名单里";
                }
            }

            if (rolesToBind.Contains("advise") && ByRole.TryGetValue("advise", out var prevAdv) && !prevAdv.Process.HasExited)
                detachOldAdvisor = true;
            foreach (var role in rolesToBind) StopLocked(role);

            if (catalogFullPath != null && !LiveHooks.CatalogLoaded)
                LiveHooks.TryLoadCatalog(catalogFullPath);

            var psi = new ProcessStartInfo(program)
            {
                WorkingDirectory = pkg.Dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            bool hasWeightsPlaceholder = false;
            bool hasEntryPlaceholder = false;
            foreach (string a in cmdTemplate.Skip(1))
            {
                if (a.Contains("{weights}", StringComparison.Ordinal)) hasWeightsPlaceholder = true;
                if (a.Contains("{entry}", StringComparison.Ordinal)) hasEntryPlaceholder = true;
                string expanded = a
                    .Replace("{port}", BridgeServer.Port.ToString())
                    .Replace("{host}", "127.0.0.1")
                    .Replace("{weights}", weightFullPath ?? "")
                    .Replace("{entry}", entryFullPath ?? "")
                    .Replace("{model_dir}", pkg.Dir);
                psi.ArgumentList.Add(expanded);
            }
            if (runtime != null && weightFullPath != null && !hasWeightsPlaceholder)
            {
                psi.ArgumentList.Add("--weights");
                psi.ArgumentList.Add(weightFullPath);
            }
            if (runtime != null && entryFullPath != null && !hasEntryPlaceholder)
            {
                psi.ArgumentList.Add("--entry");
                psi.ArgumentList.Add(entryFullPath);
            }

            psi.Environment["MODELIB_PORT"] = BridgeServer.Port.ToString();
            psi.Environment["MODELIB_HOST"] = "127.0.0.1";
            psi.Environment["MODELIB_MODEL_ID"] = pkg.Id;
            psi.Environment["MODELIB_MODEL_ROLES"] = string.Join(",", rolesToBind);
            psi.Environment["MODELIB_MODEL_DIR"] = pkg.Dir;
            if (weightFullPath != null) psi.Environment["MODELIB_WEIGHTS"] = weightFullPath;
            if (entryFullPath != null) psi.Environment["MODELIB_ENTRY"] = entryFullPath;
            if (runtime != null) psi.Environment["MODELIB_RUNTIME_DIR"] = runtime.Dir;

            string logDir = Path.Combine(ModelibConfig.DataDir, "logs");
            Directory.CreateDirectory(logDir);
            string logSuffix = rolesToBind.Length == 1 && pkg.Roles.Length > 1 ? $".{rolesToBind[0]}" : "";
            var log = new StreamWriter(Path.Combine(logDir, pkg.Id + logSuffix + ".log"), append: false) { AutoFlush = true };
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
            foreach (var role in rolesToBind) ByRole[role] = run;
            Log.Info($"[Modelib] started model {pkg.Id} ({string.Join("+", rolesToBind)}{(runtime != null ? $", runtime={runtime.Id}" : "")}): {program} (pid {proc.Id}).");
        }

        if (detachOldAdvisor)
            AdviceBroker.DetachAdvisorForSwitch();
        return null;
    }

    private static void EnsureUnixExecutable(string filePath)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = File.GetUnixFileMode(filePath);
            if ((mode & UnixFileMode.UserExecute) == 0)
                File.SetUnixFileMode(filePath, mode | UnixFileMode.UserExecute);
        }
        catch (Exception) { }  // fail-open: read-only filesystem or unsupported attribute; Process.Start will report if unexecutable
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
    /// else starts <paramref name="preferredModelId"/> (or runtime <see cref="GetPreferred"/>, or config file, or the first fitting package).
    /// </summary>
    public static string? EnsureRole(string role, string? character, string? preferredModelId = null)
    {
        var pkgs = Packages();
        string? running = RunningId(role);
        string? targetId = !string.IsNullOrWhiteSpace(preferredModelId) ? preferredModelId : GetPreferred(role);
        if (!string.IsNullOrWhiteSpace(targetId))
        {
            if (running == targetId && pkgs.Any(p => p.Id == running && p.Fits(character))) return null;
            var explicitPick = pkgs.FirstOrDefault(p => p.Id == targetId);
            if (explicitPick == null) return $"指定的模型 {targetId} 不存在";
            if (!explicitPick.Roles.Contains(role)) return $"模型包 {explicitPick.Id} 不支持 {role}";
            return Start(explicitPick.Id, character, onlyRole: role);
        }

        if (running != null && pkgs.First(p => p.Id == running).Fits(character)) return null;
        string? configured = ConfiguredId(role, character);
        var pick = configured != null
            ? pkgs.FirstOrDefault(p => p.Id == configured)
            : pkgs.FirstOrDefault(p => p.Roles.Contains(role) && p.Fits(character));
        if (pick == null)
            return configured != null ? $"配置里的模型 {configured} 不存在" : $"没有启用的模型包能做 {role}{(character != null ? $"（角色 {character}）" : "")}";
        if (!pick.Roles.Contains(role)) return $"模型包 {pick.Id} 不支持 {role}";
        return Start(pick.Id, character, onlyRole: role);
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
