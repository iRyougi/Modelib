using System.Text.Json;

namespace Modelib;

/// <summary>
/// Isolated vs client mode (decision D21). The launch scripts start an isolated copy with MODELIB_EXPECTED_HOME set;
/// a game started from Steam (e.g. with the mod from the Workshop) has no such variable and runs in client mode, where
/// Modelib writes nothing of its own to the player's profile: no start-profile restore, no unlock_all, no test speed,
/// no preference changes, and a dropped connection leaves the run as it is.
/// </summary>
internal static class ModelibMode
{
    public static bool Isolated => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MODELIB_EXPECTED_HOME"));

    public static string Name => Isolated ? "isolated" : "client";

    public static void RequireIsolated(string what)
    {
        if (!Isolated)
            throw new NotSupportedException($"正式客户端模式不提供 {what}（只在启动脚本启动的隔离副本里可用）。");
    }
}

/// <summary>
/// Optional settings file for players who start the game from Steam and cannot set environment variables:
/// <c>&lt;ApplicationData&gt;/Modelib/config.json</c> (Windows: %APPDATA%\Modelib\config.json), e.g.
/// <c>{"port": 8765, "catalog_dir": "D:/alphadefect-public/game-v0.114.0/engine/catalog"}</c>.
/// Environment variables (MODELIB_PORT, MODELIB_AD_CATALOG_DIR) take precedence. Read once, never written.
/// </summary>
internal static class ModelibConfig
{
    private static readonly Lazy<Dictionary<string, JsonElement>> Values = new(Load);

    /// <summary>
    /// &lt;ApplicationData&gt;/Modelib. APPDATA is read first: the isolated launcher redirects it, and
    /// GetFolderPath(ApplicationData) on Windows ignores the variable and would point at the real profile.
    /// </summary>
    public static string DataDir => System.IO.Path.Combine(
        Environment.GetEnvironmentVariable("APPDATA") is { Length: > 0 } appData
            ? appData : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Modelib");

    public static string Path => System.IO.Path.Combine(DataDir, "config.json");

    public static string? Get(string envName, string key)
    {
        string? env = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return Values.Value.TryGetValue(key, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText() : null;
    }

    /// <summary>A config value as JSON (no environment override), or null when absent.</summary>
    public static JsonElement? GetRaw(string key) => Values.Value.TryGetValue(key, out var v) ? v : null;

    private static Dictionary<string, JsonElement> Load()
    {
        if (!File.Exists(Path)) return new();
        using var doc = JsonDocument.Parse(File.ReadAllText(Path));
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    }
}
