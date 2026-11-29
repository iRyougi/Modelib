using System.Text.Json;

namespace Modelib.Adapters;

/// <summary>
/// Which AlphaDefect observation formats the vendored f77831b encoder can produce, and what has been verified in the
/// live client (pure: no game types, so the test project links it). See proposal §3.1 and decision D12.
/// </summary>
public static class AlphaDefectFormats
{
    public const int Min = 19;
    public const int Max = 29;

    /// <summary>The upstream encoder's process-wide switch for the v0.113.0 observation fixes (read once, at type init).</summary>
    public const string NoFix113EnvVar = "STS2_OBS_NO_FIX113";

    /// <summary>
    /// Live verification level per format: "policy" = whole runs driven by a trained network matched the reference
    /// engine frame for frame; "frames" = random-action runs matched; "none" = not run in the live client yet.
    /// </summary>
    public static string VerifiedLive(int format) => format switch
    {
        // LINEP0001-0005 against the reference engine, Windows, instant x4. 23: Silent 4,446 frames with our own Silent model
        // (macOS and Windows, 2026-11-28..29) and 3,811 with AD silent_ema_v26428; 19 Defect 3,798; 20 Regent 4,710;
        // 27 Fool 4,261; 28 Ironclad 3,643 and Necrobinder 3,748 (AD released weights, 2026-11-29).
        19 or 20 or 23 or 27 or 28 => "policy",
        // Seeded random actions, 2026-11-29: 21 Silent 195 frames, 22 Ironclad 200, 24/25/26 Fool 188 each, 29 Ironclad 200.
        21 or 22 or 24 or 25 or 26 or 29 => "frames",
        _ => "none",
    };

    /// <summary>
    /// Validates the requested format. Null means "per character" (upstream FormatFor). Anything outside 19-29 is
    /// refused: the upstream encoder would silently encode a format below 19 as format 19.
    /// </summary>
    public static int? Validate(int? format)
    {
        if (format is null) return null;
        if (format < Min || format > Max)
            throw new NotSupportedException($"AlphaDefect 观测格式 {format} 不支持：本编码器（f77831b）只能产出格式 {Min}–{Max}，小于 {Min} 的格式会被静默按 {Min} 编码。");
        return format;
    }

    /// <summary>Reads an optional integer "obs_format" from the hello adapter parameters.</summary>
    public static int? ParseObsFormat(JsonElement adapterParams)
    {
        if (!adapterParams.TryGetProperty("obs_format", out var p) || p.ValueKind == JsonValueKind.Null)
            return null;
        if (p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out int v))
            throw new ArgumentException("adapter.obs_format 必须是整数。");
        return Validate(v);
    }

    /// <summary>The value the upstream encoder will use for NoFix113 in this process (it reads the variable once).</summary>
    public static bool NoFix113From(string? envValue) => envValue == "1";

    /// <summary>Throws when the client asked for a NoFix113 value other than the one this process runs with.</summary>
    public static void CheckNoFix113(JsonElement adapterParams, bool actual)
    {
        if (!adapterParams.TryGetProperty("no_fix113", out var p) || p.ValueKind == JsonValueKind.Null)
            return;
        if (p.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException("adapter.no_fix113 必须是布尔值。");
        if (p.GetBoolean() != actual)
            throw new NotSupportedException(
                $"adapter.no_fix113={p.GetBoolean().ToString().ToLowerInvariant()} 与客户端进程的实际取值 {actual.ToString().ToLowerInvariant()} 不一致；" +
                $"它按进程设定，请用 MODELIB_AD_NO_FIX113 重启客户端。");
    }
}
