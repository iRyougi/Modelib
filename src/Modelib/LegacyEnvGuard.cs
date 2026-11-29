using System.Collections;

namespace Modelib;

/// <summary>
/// Fails closed on environment variables from the pre-rename bridge (LiveBridge, 2026-11-28..29).
/// A silently ignored old name could, for example, drop competition mode (ADPORT_LIVE_COMPETITION=1),
/// so every old name present is reported with its replacement and the bridge refuses to work.
/// </summary>
public static class LegacyEnvGuard
{
    private const string OldLivePrefix = "ADPORT_LIVE_";

    /// <summary>The replacement name for a pre-rename variable, or null when the name is not a legacy one.</summary>
    public static string? Replacement(string name)
    {
        if (name == "ADPORT_LIVE_CATALOG_DIR") return "MODELIB_AD_CATALOG_DIR";
        if (name == "ADPORT_PUBLIC_ENGINE") return "(none: unset it, the encoder is vendored)";
        if (name.StartsWith(OldLivePrefix, StringComparison.Ordinal) && name.Length > OldLivePrefix.Length)
            return "MODELIB_" + name[OldLivePrefix.Length..];
        return null;
    }

    /// <summary>"OLD -> NEW" for every legacy variable set in <paramref name="environment"/>, sorted by name.</summary>
    public static IReadOnlyList<string> Find(IDictionary environment)
    {
        var found = new List<string>();
        foreach (DictionaryEntry entry in environment)
        {
            if (entry.Key is string name && Replacement(name) is { } replacement)
                found.Add($"{name} -> {replacement}");
        }
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    /// <summary>Error message naming every legacy variable, or null when none is set.</summary>
    public static string? Check(IDictionary environment)
    {
        var found = Find(environment);
        return found.Count == 0
            ? null
            : "检测到改名前的环境变量（LiveBridge 已改名 Modelib），请改用新名后重启客户端：" + string.Join("；", found);
    }
}
