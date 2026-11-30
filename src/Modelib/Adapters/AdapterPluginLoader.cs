using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Modelib.Protocol;

namespace Modelib.Adapters;

/// <summary>
/// Pure discovery and loading logic for observation-adapter plugin assemblies (no game or Godot types, linked by
/// Modelib.Tests). Scans <c>&lt;Modelib.dll dir&gt;/adapters/*.dll</c> plus <c>"modelib_adapter"</c> declarations in
/// enabled game mod manifests, hashing and loading the exact same byte buffer so competition mode's SHA-256 allow-list
/// (<c>MODELIB_ADAPTER_SHA256</c>) cannot be bypassed by a swap between check and load.
/// Supports incremental mod discovery via <see cref="ScanState"/> so early reads (before all mods finish loading)
/// never permanently miss later-loaded adapter mods.
/// </summary>
public static class AdapterPluginLoader
{
    public const string AllowListEnvVar = "MODELIB_ADAPTER_SHA256";

    private static readonly StringComparer PathCmp =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public sealed record ModDir(string ModId, string Directory);

    public sealed record DiscoveredPlugin(string FullPath, string SourceLabel, string LogName);

    /// <summary>Tracks already-scanned directories and plugin paths across incremental discovery passes.</summary>
    public sealed class ScanState
    {
        public bool LocalScanned { get; set; }
        public HashSet<string> ScannedModKeys { get; } = new(StringComparer.Ordinal);
        public HashSet<string> SeenPluginPaths { get; } = new(PathCmp);
        internal List<string> PluginSearchDirs { get; } = new();
        internal AssemblyLoadContext? AttachedContext { get; set; }
    }

    public static HashSet<string> ParseAllowList(string? raw) =>
        (raw ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Scans enabled game mod directories (sorted deterministically by <c>ModId</c>) for manifests matching
    /// <c>"id" == ModId</c> that declare <c>"modelib_adapter"</c>. Skips <paramref name="selfModDir"/> (Modelib itself)
    /// and any mod already present in <paramref name="scannedModKeys"/>. Failures are recorded into
    /// <paramref name="problems"/> (fail-open).
    /// </summary>
    public static IReadOnlyList<DiscoveredPlugin> DiscoverModPlugins(
        IEnumerable<ModDir> loadedMods,
        string? selfModDir,
        ICollection<string> problems,
        ISet<string>? scannedModKeys = null,
        Func<string, string, string[]>? getFiles = null)
    {
        var results = new List<DiscoveredPlugin>();
        string? normalizedSelf = SafeNormalizeDir(selfModDir);
        Func<string, string, string[]> listFiles = getFiles ?? Directory.GetFiles;

        foreach (var mod in loadedMods
                     .OrderBy(m => m.ModId, StringComparer.Ordinal)
                     .ThenBy(m => m.Directory, PathCmp))
        {
            if (string.IsNullOrWhiteSpace(mod.ModId) || string.IsNullOrWhiteSpace(mod.Directory)) continue;

            string? normalizedDir = SafeNormalizeDir(mod.Directory);
            if (normalizedDir == null)
            {
                problems.Add($"mod:{mod.ModId}: 目录路径无效：{mod.Directory}");
                continue;
            }
            if (normalizedSelf != null && PathCmp.Equals(normalizedSelf, normalizedDir))
                continue;
            if (!Directory.Exists(normalizedDir))
                continue;

            string modKey = BuildModKey(mod.ModId, normalizedDir);
            if (scannedModKeys != null && !scannedModKeys.Add(modKey))
                continue;

            string[] files;
            try
            {
                files = listFiles(normalizedDir, "*.json");
            }
            catch (Exception ex)
            {
                // fail-open: unreadable or vanished mod directory must not prevent other mods or built-ins from loading.
                problems.Add($"mod:{mod.ModId}: 扫描目录失败 {ex.GetType().Name}: {ex.Message}");
                continue;
            }

            foreach (string file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                string fileName = Path.GetFileName(file);
                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(File.ReadAllText(file));
                }
                catch (Exception ex)
                {
                    // fail-open: report broken manifest matching the mod id; silently ignore unrelated non-JSON files.
                    if (Path.GetFileNameWithoutExtension(file).Equals(mod.ModId, StringComparison.OrdinalIgnoreCase))
                        problems.Add($"mod:{mod.ModId}/{fileName}: JSON 解析失败：{ex.Message}");
                    continue;
                }

                using (doc)
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Object
                        || !doc.RootElement.TryGetProperty("id", out var mid)
                        || mid.ValueKind != JsonValueKind.String
                        || !string.Equals(mid.GetString(), mod.ModId, StringComparison.Ordinal))
                        continue;

                    if (!doc.RootElement.TryGetProperty(ModelPackValidator.AdapterManifestKey, out var adapterDesc))
                        continue;

                    try
                    {
                        foreach (var spec in ModelPackValidator.ParseAdapterAssemblies(adapterDesc, normalizedDir, "mod"))
                        {
                            string label = $"mod:{mod.ModId}/{spec.RelativePath}";
                            results.Add(new DiscoveredPlugin(spec.FullPath, label, label));
                        }
                    }
                    catch (Exception ex)
                    {
                        // fail-open: invalid modelib_adapter declaration is reported without blocking other mods.
                        problems.Add($"mod:{mod.ModId}/{fileName}: {ex.Message}");
                    }
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Loads adapter plugins from <paramref name="localPluginDir"/> (<c>adapters/*.dll</c>) followed by
    /// <paramref name="loadedMods"/> (<c>"modelib_adapter"</c>), sharing the exact same byte-hash, competition-mode
    /// SHA-256 allow-list, <see cref="AssemblyLoadContext.LoadFromStream(Stream)"/>, reflection, and fail-open logic.
    /// Pass a persistent <paramref name="state"/> to perform fast incremental discovery as new mods load.
    /// </summary>
    public static void LoadAll<TAdapter>(
        string? localPluginDir,
        IEnumerable<ModDir> loadedMods,
        string? selfModDir,
        AssemblyLoadContext context,
        bool competition,
        IReadOnlySet<string> allowedSha256,
        Func<TAdapter, string, string, bool> tryAddAdapter,
        ICollection<string> problems,
        Action<string, int, string>? onLoaded = null,
        Action<string, Exception>? onError = null,
        ScanState? state = null,
        Func<string, string, string[]>? getFiles = null)
    {
        ScanState scanState = state ?? new ScanState();
        Func<string, string, string[]> listFiles = getFiles ?? Directory.GetFiles;
        var plugins = new List<DiscoveredPlugin>();

        if (!scanState.LocalScanned)
        {
            scanState.LocalScanned = true;
            if (!string.IsNullOrEmpty(localPluginDir) && Directory.Exists(localPluginDir))
            {
                try
                {
                    foreach (string path in listFiles(localPluginDir, "*.dll").OrderBy(p => p, StringComparer.Ordinal))
                    {
                        string name = Path.GetFileName(path);
                        plugins.Add(new DiscoveredPlugin(Path.GetFullPath(path), $"plugin:{name}", name));
                    }
                }
                catch (Exception ex)
                {
                    // fail-open: unreadable adapters/ directory must not block built-in or mod-declared adapters.
                    problems.Add($"{localPluginDir}: 扫描插件目录失败 {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        plugins.AddRange(DiscoverModPlugins(loadedMods, selfModDir, problems, scanState.ScannedModKeys, listFiles));

        EnsureSiblingResolver(context, scanState, competition, allowedSha256, problems);

        foreach (var plugin in plugins)
        {
            string fullPath = Path.GetFullPath(plugin.FullPath);
            if (!scanState.SeenPluginPaths.Add(fullPath)) continue;

            try
            {
                // Hash and load the same bytes, so a file swapped between the allow-list check and the load cannot slip in.
                byte[] bytes = File.ReadAllBytes(fullPath);
                string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                if (competition && !allowedSha256.Contains(sha))
                {
                    problems.Add($"{plugin.LogName}: 比赛模式下 sha256 {sha} 不在 {AllowListEnvVar} 白名单里，未加载");
                    continue;
                }

                string? parentDir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    lock (scanState.PluginSearchDirs)
                    {
                        if (!scanState.PluginSearchDirs.Contains(parentDir, PathCmp))
                            scanState.PluginSearchDirs.Add(parentDir);
                    }
                }

                Assembly asm = context.LoadFromStream(new MemoryStream(bytes));
                int matchedTypes = 0;
                int added = 0;
                foreach (Type t in asm.GetExportedTypes().OrderBy(t => t.FullName, StringComparer.Ordinal))
                {
                    if (t.IsAbstract || !typeof(TAdapter).IsAssignableFrom(t) || t.GetConstructor(Type.EmptyTypes) == null)
                        continue;
                    matchedTypes++;
                    try
                    {
                        if (tryAddAdapter((TAdapter)Activator.CreateInstance(t)!, plugin.SourceLabel, sha))
                            added++;
                    }
                    catch (Exception ex)
                    {
                        // fail-open: other adapter types in the same plugin stay usable; this one is reported in status/hello.
                        problems.Add($"{plugin.LogName}: 适配器类型 {t.FullName} 初始化失败 {ex.GetBaseException().GetType().Name}: {ex.GetBaseException().Message}");
                    }
                }

                if (matchedTypes == 0)
                    problems.Add($"{plugin.LogName}: 没有找到实现 {typeof(TAdapter).Name} 的公开类型");
                else if (added > 0)
                    onLoaded?.Invoke(plugin.LogName, added, sha);
            }
            catch (Exception ex)
            {
                // fail-open: one broken plugin must not take the built-in adapters down; the failure is reported in status/hello.
                problems.Add($"{plugin.LogName}: 加载失败 {ex.GetBaseException().GetType().Name}: {ex.GetBaseException().Message}");
                onError?.Invoke(plugin.LogName, ex);
            }
        }
    }

    private static void EnsureSiblingResolver(
        AssemblyLoadContext context,
        ScanState scanState,
        bool competition,
        IReadOnlySet<string> allowedSha256,
        ICollection<string> problems)
    {
        if (ReferenceEquals(scanState.AttachedContext, context)) return;
        scanState.AttachedContext = context;
        context.Resolving += (alc, asmName) =>
        {
            if (string.IsNullOrWhiteSpace(asmName.Name)) return null;
            string[] dirs;
            lock (scanState.PluginSearchDirs) dirs = scanState.PluginSearchDirs.ToArray();
            foreach (string dir in dirs)
            {
                string candidate = Path.Combine(dir, asmName.Name + ".dll");
                if (!File.Exists(candidate)) continue;
                try
                {
                    byte[] depBytes = File.ReadAllBytes(candidate);
                    string depSha = Convert.ToHexString(SHA256.HashData(depBytes)).ToLowerInvariant();
                    if (competition && !allowedSha256.Contains(depSha))
                    {
                        lock (problems)
                            problems.Add($"{Path.GetFileName(candidate)}: 比赛模式下附属依赖 sha256 {depSha} 不在 {AllowListEnvVar} 白名单里，未加载");
                        return null;
                    }
                    return alc.LoadFromStream(new MemoryStream(depBytes));
                }
                catch (Exception)
                {
                    // fail-open: unreadable sibling DLL falls through to standard runtime TypeLoadException reporting.
                    return null;
                }
            }
            return null;
        };
    }

    private static string BuildModKey(string modId, string normalizedDir) =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? $"{modId}\0{normalizedDir.ToLowerInvariant()}" : $"{modId}\0{normalizedDir}";

    private static string? SafeNormalizeDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        try
        {
            return Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            // fail-open: malformed path returns null so caller records a clean problem entry without crashing discovery.
            return null;
        }
    }
}
