using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using MegaCrit.Sts2.Core.Logging;

namespace Modelib.Adapters;

/// <summary>
/// Built-in adapters plus plugin assemblies from <c>&lt;Modelib.dll dir&gt;/adapters/*.dll</c>, loaded into the same
/// AssemblyLoadContext as Modelib (the game's ModManager loads mods into its own context with LoadFromAssemblyPath),
/// so plugins see the same Modelib and game types.
/// Competition mode (MODELIB_COMPETITION=1) loads a plugin only when its SHA-256 is listed in MODELIB_ADAPTER_SHA256
/// (comma separated); everything skipped or failed is reported in status and hello instead of being dropped silently.
/// </summary>
internal static class AdapterRegistry
{
    public const string PluginDirName = "adapters";
    public const string AllowListEnvVar = "MODELIB_ADAPTER_SHA256";

    public sealed record Entry(IObservationAdapter Adapter, string Source, string? Sha256);

    private static readonly object Gate = new();
    private static Dictionary<string, Entry>? _entries;
    private static readonly List<string> Problems = new();

    public static IReadOnlyDictionary<string, Entry> Entries
    {
        get { EnsureLoaded(); return _entries!; }
    }

    public static IReadOnlyList<string> LoadProblems
    {
        get { EnsureLoaded(); lock (Gate) return Problems.ToArray(); }
    }

    public static Entry Get(string id) =>
        Entries.TryGetValue(id, out var e)
            ? e
            : throw new NotSupportedException($"未知的观测适配器 \"{id}\"（可用：{string.Join("、", Entries.Keys)}）。");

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
            if (_entries != null) return;
            var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            Add(entries, new AlphaDefectAdapter(), "builtin", null);
            Add(entries, new NoneAdapter(), "builtin", null);
            LoadPlugins(entries);
            _entries = entries;
        }
    }

    private static void Add(Dictionary<string, Entry> entries, IObservationAdapter adapter, string source, string? sha)
    {
        if (entries.ContainsKey(adapter.Id))
        {
            Problems.Add($"{source}: 适配器 id \"{adapter.Id}\" 重复，已跳过");
            return;
        }
        entries[adapter.Id] = new Entry(adapter, source, sha);
    }

    private static void LoadPlugins(Dictionary<string, Entry> entries)
    {
        string? modDir = Path.GetDirectoryName(typeof(AdapterRegistry).Assembly.Location);
        if (string.IsNullOrEmpty(modDir)) return;
        string pluginDir = Path.Combine(modDir, PluginDirName);
        if (!Directory.Exists(pluginDir)) return;

        bool competition = TestSpeed.Competition;
        var allowed = (Environment.GetEnvironmentVariable(AllowListEnvVar) ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        var context = AssemblyLoadContext.GetLoadContext(typeof(AdapterRegistry).Assembly) ?? AssemblyLoadContext.Default;

        foreach (string path in Directory.GetFiles(pluginDir, "*.dll").OrderBy(p => p, StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path);
            try
            {
                // Hash and load the same bytes, so a file swapped between the allow-list check and the load cannot slip in.
                byte[] bytes = File.ReadAllBytes(path);
                string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                if (competition && !allowed.Contains(sha))
                {
                    Problems.Add($"{name}: 比赛模式下 sha256 {sha} 不在 {AllowListEnvVar} 白名单里，未加载");
                    continue;
                }
                Assembly asm = context.LoadFromStream(new MemoryStream(bytes));
                int found = 0;
                foreach (Type t in asm.GetExportedTypes())
                {
                    if (t.IsAbstract || !typeof(IObservationAdapter).IsAssignableFrom(t) || t.GetConstructor(Type.EmptyTypes) == null)
                        continue;
                    try
                    {
                        Add(entries, (IObservationAdapter)Activator.CreateInstance(t)!, $"plugin:{name}", sha);
                        found++;
                    }
                    catch (Exception ex)
                    {
                        // fail-open: other adapter types in the same plugin stay usable; this one is reported in status/hello.
                        Problems.Add($"{name}: 适配器类型 {t.FullName} 初始化失败 {ex.GetBaseException().GetType().Name}: {ex.GetBaseException().Message}");
                    }
                }
                if (found == 0)
                    Problems.Add($"{name}: 没有找到实现 IObservationAdapter 的公开类型");
                else
                    Log.Info($"[Modelib] Loaded {found} adapter(s) from plugin {name} (sha256={sha}).");
            }
            catch (Exception ex)
            {
                // fail-open: one broken plugin must not take the built-in adapters down; the failure is reported in status/hello.
                Problems.Add($"{name}: 加载失败 {ex.GetBaseException().GetType().Name}: {ex.GetBaseException().Message}");
                Log.Error($"[Modelib] Failed to load adapter plugin {name}: {ex}");
            }
        }
    }
}
