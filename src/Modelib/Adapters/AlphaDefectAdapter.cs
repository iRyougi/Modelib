using System.Text.Json;
using Sts2Headless;

namespace Modelib.Adapters;

/// <summary>
/// The vendored AlphaDefect-Public f77831b observation encoder, formats 19-29 (decision D12).
/// Parameters: <c>obs_format</c> (19-29; omitted = per character, as upstream FormatFor), <c>labels</c>,
/// <c>route_summary</c>, <c>no_fix113</c> (must equal this process's value). Privileged, future-content and oracle
/// features are forced off and cannot be requested.
/// </summary>
internal sealed class AlphaDefectAdapter : IObservationAdapter
{
    public const string AdapterId = "alphadefect";
    public const string UpstreamCommit = "f77831b";

    public string Id => AdapterId;
    public string Version => UpstreamCommit;

    private static bool NoFix113 => AlphaDefectFormats.NoFix113From(Environment.GetEnvironmentVariable(AlphaDefectFormats.NoFix113EnvVar));

    public IReadOnlyDictionary<string, object?> Describe()
    {
        var formats = new Dictionary<string, string>();
        for (int f = AlphaDefectFormats.Min; f <= AlphaDefectFormats.Max; f++)
            formats[f.ToString()] = AlphaDefectFormats.VerifiedLive(f);
        return new Dictionary<string, object?>
        {
            ["formats_verified_live"] = formats,
            ["default_format"] = "per character (DEFECT 19, REGENT 20, SILENT 23, FOOL 27, NECROBINDER 28, IRONCLAD 29)",
            ["no_fix113"] = NoFix113,
            ["parameters"] = new[] { "obs_format", "labels", "route_summary", "no_fix113" },
        };
    }

    public IObservationEncoder Open(JsonElement adapterParams)
    {
        Modelib.Protocol.ProtocolV1.RejectUnknownAdapterParams(adapterParams, "obs_format", "labels", "route_summary", "no_fix113");
        if (!LiveHooks.TryLoadCatalog())
            throw new NotSupportedException("alphadefect 适配器需要 AlphaDefect 的 catalog：" + LiveHooks.CatalogProblem);
        int? format = AlphaDefectFormats.ParseObsFormat(adapterParams);
        bool labels = GetBool(adapterParams, "labels");
        bool routeSummary = GetBool(adapterParams, "route_summary");
        AlphaDefectFormats.CheckNoFix113(adapterParams, NoFix113);
        return new Encoder(format, labels, routeSummary, NoFix113);
    }

    private static bool GetBool(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return false;
        if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException($"adapter.{name} 必须是布尔值。");
        return v.GetBoolean();
    }

    private sealed class Encoder(int? format, bool labels, bool routeSummary, bool noFix113) : IObservationEncoder
    {
        public string Fingerprint => $"{AdapterId}@{UpstreamCommit}:fmt={format?.ToString() ?? "auto"}:labels={labels}:route={routeSummary}:nofix113={noFix113}";

        public IReadOnlyDictionary<string, object?> Info => new Dictionary<string, object?>
        {
            ["obs_format"] = format,
            ["labels"] = labels,
            ["route_summary"] = routeSummary,
            ["no_fix113"] = noFix113,
            ["verified_live"] = format is int f ? AlphaDefectFormats.VerifiedLive(f) : "per character",
        };

        // Same frozen configuration the bridge applied at reset before modelib/1 (LiveRunController, formerly Server.cs:198-214).
        public void OnReset()
        {
            Observation.Stage = 0;
            Observation.BossPrev = 0;
            Observation.BossNext = 0;
            Observation.Privileged = false;
            Observation.FutureContent = false;
            Observation.Oracle = false;
            Observation.RouteSummary = routeSummary;
            Observation.FormatOverride = format;
        }

        public byte[] Encode(RunSession run, Decision decision) => Observation.Build(run, decision, labels).Serialize();
    }
}

/// <summary>
/// Adapter "none": no observation bytes, only the frame header (decision and candidate descriptors). For clients that
/// build their own observation from the descriptors, and for protocol tests.
/// </summary>
internal sealed class NoneAdapter : IObservationAdapter
{
    public string Id => "none";
    public string Version => "1";
    public IReadOnlyDictionary<string, object?> Describe() => new Dictionary<string, object?> { ["parameters"] = Array.Empty<string>() };
    public IObservationEncoder Open(JsonElement adapterParams)
    {
        Modelib.Protocol.ProtocolV1.RejectUnknownAdapterParams(adapterParams);
        return new Encoder();
    }

    private sealed class Encoder : IObservationEncoder
    {
        public string Fingerprint => "none@1";
        public IReadOnlyDictionary<string, object?> Info => new Dictionary<string, object?>();
        public void OnReset()
        {
            // The vendored encoder's static switches still drive EncodingWriteGuard's privileged-off checks.
            Observation.Privileged = false;
            Observation.FutureContent = false;
            Observation.Oracle = false;
        }
        public byte[] Encode(RunSession run, Decision decision) => Array.Empty<byte>();
    }
}
