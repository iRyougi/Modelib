using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace Modelib.Adapters;

/// <summary>
/// Built-in adapters plus plugin assemblies from <c>&lt;Modelib.dll dir&gt;/adapters/*.dll</c> and enabled game mods
/// declaring <c>"modelib_adapter"</c> in their mod manifest, loaded into the same AssemblyLoadContext as Modelib (the
/// game's ModManager loads mods into its own context with LoadFromAssemblyPath), so plugins see the same Modelib and
/// game types.
/// Competition mode (MODELIB_COMPETITION=1) loads a plugin only when its SHA-256 is listed in MODELIB_ADAPTER_SHA256
/// (comma separated); everything skipped or failed is reported in status and hello instead of being dropped silently.
/// </summary>
internal static class AdapterRegistry
{
    public const string PluginDirName = "adapters";
    public const string AllowListEnvVar = AdapterPluginLoader.AllowListEnvVar;

    public sealed record Entry(IObservationAdapter Adapter, string Source, string? Sha256);

    private static readonly object Gate = new();
    private static Dictionary<string, Entry>? _entries;
    private static IReadOnlyDictionary<string, Entry> _snapshot = new Dictionary<string, Entry>(StringComparer.Ordinal);
    private static readonly List<string> Problems = new();
    private static readonly AdapterPluginLoader.ScanState PluginScanState = new();

    public static IReadOnlyDictionary<string, Entry> Entries
    {
        get { EnsureLoaded(); return _snapshot; }
    }

    public static IReadOnlyList<string> LoadProblems
    {
        get { EnsureLoaded(); lock (Gate) return Problems.ToArray(); }
    }

    /// <summary>Incrementally scans any newly loaded game mods for <c>"modelib_adapter"</c> plugins without disturbing open encoders.</summary>
    public static void ScanNewModPlugins() => EnsureLoaded();

    public static Entry Get(string id)
    {
        var entries = Entries;
        return entries.TryGetValue(id, out var e)
            ? e
            : throw new NotSupportedException($"未知的观测适配器 \"{id}\"（可用：{string.Join("、", entries.Keys)}）。");
    }

    public static IReadOnlyList<Dictionary<string, object?>> DescribeAll() =>
        Entries.Values.Select(e => new Dictionary<string, object?>
        {
            ["id"] = e.Adapter.Id,
            ["version"] = e.Adapter.Version,
            ["source"] = e.Source,
            ["sha256"] = e.Sha256,
            ["describe"] = SafeDescribe(e),
        }).ToList();

    private static object SafeDescribe(Entry e)
    {
        try
        {
            return e.Adapter.Describe();
        }
        catch (Exception ex)
        {
            // fail-open: a plugin's broken Describe must not fail status/hello for every client; the error is returned in its place.
            return new Dictionary<string, object?> { ["error"] = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            bool changed = false;
            if (_entries == null)
            {
                _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
                changed |= Add(_entries, new AlphaDefectAdapter(), "builtin", null);
                changed |= Add(_entries, new NoneAdapter(), "builtin", null);
            }
            changed |= LoadPluginsLocked(_entries);
            if (changed)
                _snapshot = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal);
        }
    }

    private static bool Add(Dictionary<string, Entry> entries, IObservationAdapter adapter, string source, string? sha)
    {
        if (entries.ContainsKey(adapter.Id))
        {
            Problems.Add($"{source}: 适配器 id \"{adapter.Id}\" 重复，已跳过");
            return false;
        }
        entries[adapter.Id] = new Entry(adapter, source, sha);
        return true;
    }

    private static bool LoadPluginsLocked(Dictionary<string, Entry> entries)
    {
        string? modDir = Path.GetDirectoryName(typeof(AdapterRegistry).Assembly.Location);
        string? pluginDir = string.IsNullOrEmpty(modDir) ? null : Path.Combine(modDir, PluginDirName);
        var allowed = AdapterPluginLoader.ParseAllowList(Environment.GetEnvironmentVariable(AllowListEnvVar));
        var context = AssemblyLoadContext.GetLoadContext(typeof(AdapterRegistry).Assembly) ?? AssemblyLoadContext.Default;
        bool addedAny = false;

        AdapterPluginLoader.LoadAll<IObservationAdapter>(
            pluginDir,
            EnumerateLoadedMods(),
            modDir,
            context,
            TestSpeed.Competition,
            allowed,
            (adapter, source, sha) =>
            {
                bool added = Add(entries, adapter, source, sha);
                addedAny |= added;
                return added;
            },
            Problems,
            onLoaded: (name, count, sha) => Log.Info($"[Modelib] Loaded {count} adapter(s) from plugin {name} (sha256={sha})."),
            onError: (name, ex) => Log.Error($"[Modelib] Failed to load adapter plugin {name}: {ex}"),
            state: PluginScanState);

        return addedAny;
    }

    private static IReadOnlyList<AdapterPluginLoader.ModDir> EnumerateLoadedMods()
    {
        var mods = new List<AdapterPluginLoader.ModDir>();
        try
        {
            var loaded = ModManager.Mods;
            if (loaded == null) return mods;
            foreach (var mod in loaded)
            {
                if (mod.state != ModLoadState.Loaded || string.IsNullOrEmpty(mod.path) || mod.manifest?.id is not { } modId)
                    continue;
                string dir = Directory.Exists(mod.path) ? mod.path : Path.GetDirectoryName(mod.path) ?? mod.path;
                mods.Add(new AdapterPluginLoader.ModDir(modId, dir));
            }
        }
        catch (Exception ex)
        {
            // fail-open: ModManager may be unavailable outside the live client or early in boot; built-in and local plugins still load.
            Log.Error($"[Modelib] Failed to enumerate loaded mods for modelib_adapter plugins: {ex}");
        }
        return mods;
    }
}
