using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Modelib.Protocol;

/// <summary>
/// Wire protocol <c>modelib/1</c> (pure: no game types, so the test project links it).
/// Requests: one JSON object per line with a string "op". Replies: int32 little-endian length, then a payload whose
/// first byte is its kind: 0 = JSON object, 1 = decision frame, 2 = error (UTF-8 message).
/// A decision frame is: kind byte 1, int32 little-endian header length, the UTF-8 JSON header (decision and candidate
/// descriptors), then the observation adapter's bytes (possibly empty).
/// Every connection must send "hello" before any op other than "status", "hello" and "close".
/// </summary>
public static class ProtocolV1
{
    public const string Name = "modelib/1";
    public const byte KindJson = 0;
    public const byte KindFrame = 1;
    public const byte KindError = 2;

    /// <summary>Ops a connection may send before hello (read-only or connection control).</summary>
    public static readonly IReadOnlySet<string> OpsBeforeHello = new HashSet<string>(StringComparer.Ordinal) { "hello", "status", "close" };

    /// <summary>
    /// Capabilities that do not exist in this protocol and are refused when requested: anything that reads hidden
    /// state or the future, or that saves, restores, reseeds or branches a run (proposal §1.1).
    /// </summary>
    public static readonly IReadOnlySet<string> ForbiddenCapabilities = new HashSet<string>(StringComparer.Ordinal)
    {
        "privileged", "oracle", "future_content", "snapshots", "resolve", "snapshot", "restore", "reseed", "branch", "replay",
    };

    /// <summary>Optional capabilities a client may ask for; hello replies with the subset this bridge grants.</summary>
    public const string CapVisibleState = "visible_state";
    public const string CapAttach = "attach";
    public const string CapAdvise = "advise";
    public static readonly IReadOnlyList<string> OptionalCapabilities = new[] { "descriptors", "unlock_all", "abort_run", "test_speed", CapVisibleState, CapAttach, CapAdvise };

    /// <summary>Reset fields that moved to the hello adapter parameters in modelib/1.</summary>
    public static readonly IReadOnlyList<string> FieldsMovedToHello = new[] { "obs_format", "labels", "route_summary" };

    public sealed record Hello(string AdapterId, JsonElement AdapterParams, IReadOnlyList<string> Capabilities);

    /// <summary>Parses and validates a hello request; throws <see cref="ArgumentException"/> or <see cref="NotSupportedException"/>.</summary>
    public static Hello ParseHello(JsonElement req)
    {
        if (!req.TryGetProperty("protocol", out var proto) || proto.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"hello 缺少字符串字段 \"protocol\"（应为 \"{Name}\"）。");
        if (!string.Equals(proto.GetString(), Name, StringComparison.Ordinal))
            throw new NotSupportedException($"不支持的协议版本 \"{proto.GetString()}\"，本桥只支持 \"{Name}\"。");

        if (!req.TryGetProperty("adapter", out var adapter) || adapter.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("hello 缺少对象字段 \"adapter\"（至少含 \"id\"）。");
        if (!adapter.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idProp.GetString()))
            throw new ArgumentException("hello.adapter 缺少非空字符串字段 \"id\"。");

        var caps = new List<string>();
        if (req.TryGetProperty("capabilities", out var capsProp))
        {
            if (capsProp.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("hello.capabilities 必须是字符串数组。");
            foreach (var c in capsProp.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("hello.capabilities 必须是字符串数组。");
                string cap = c.GetString()!;
                if (ForbiddenCapabilities.Contains(cap))
                    throw new NotSupportedException($"不支持: {cap}（modelib/1 不提供任何读取隐藏信息、预知或存读档类能力）。");
                if (!OptionalCapabilities.Contains(cap))
                    throw new NotSupportedException($"未知能力: {cap}（可选能力：{string.Join("、", OptionalCapabilities)}）。");
                caps.Add(cap);
            }
        }

        return new Hello(idProp.GetString()!, adapter.Clone(), caps);
    }

    /// <summary>
    /// Throws on any adapter parameter other than "id" and <paramref name="allowed"/>: a misspelt parameter must not
    /// silently fall back to its default (e.g. "label" instead of "labels").
    /// </summary>
    public static void RejectUnknownAdapterParams(JsonElement adapterParams, params string[] allowed)
    {
        foreach (var p in adapterParams.EnumerateObject())
        {
            if (p.Name != "id" && Array.IndexOf(allowed, p.Name) < 0)
                throw new ArgumentException(
                    $"适配器参数 \"{p.Name}\" 未知（可用：{(allowed.Length == 0 ? "无" : string.Join("、", allowed))}）。");
        }
    }

    /// <summary>Throws when a reset still carries a field that modelib/1 moved into the hello adapter parameters.</summary>
    public static void RejectFieldsMovedToHello(JsonElement resetReq)
    {
        foreach (string f in FieldsMovedToHello)
        {
            if (resetReq.TryGetProperty(f, out _))
                throw new ArgumentException($"reset 字段 \"{f}\" 在 {Name} 里移到了 hello 的 adapter 参数中，请从 reset 里去掉。");
        }
    }

    public static byte[] JsonPayload(byte[] utf8Json) => Prefix(KindJson, utf8Json);

    public static byte[] ErrorPayload(string message) => Prefix(KindError, Encoding.UTF8.GetBytes(message));

    public static byte[] FramePayload(byte[] utf8Header, byte[] adapterBytes)
    {
        var payload = new byte[1 + 4 + utf8Header.Length + adapterBytes.Length];
        payload[0] = KindFrame;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(1, 4), utf8Header.Length);
        utf8Header.CopyTo(payload, 5);
        adapterBytes.CopyTo(payload, 5 + utf8Header.Length);
        return payload;
    }

    /// <summary>Splits a decision-frame payload into its JSON header and adapter bytes (used by tests and diagnostics).</summary>
    public static (byte[] Header, byte[] AdapterBytes) SplitFrame(byte[] payload)
    {
        if (payload.Length < 5 || payload[0] != KindFrame)
            throw new ArgumentException("不是决策帧。");
        int headerLen = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(1, 4));
        if (headerLen < 0 || 5 + headerLen > payload.Length)
            throw new ArgumentException($"决策帧头长度越界: {headerLen}");
        return (payload.AsSpan(5, headerLen).ToArray(), payload.AsSpan(5 + headerLen).ToArray());
    }

    /// <summary>
    /// Index of the one candidate whose descriptor equals <paramref name="wanted"/> (JSON value equality: same keys,
    /// numbers compared by value, key order ignored). Throws when none or more than one matches.
    /// </summary>
    public static int MatchDescriptor(IReadOnlyList<JsonElement> candidates, JsonElement wanted)
    {
        int found = -1;
        for (int i = 0; i < candidates.Count; i++)
        {
            if (!JsonEquals(candidates[i], wanted)) continue;
            if (found >= 0)
                throw new ArgumentException($"描述符同时匹配候选 {found} 与 {i}，无法确定。");
            found = i;
        }
        if (found < 0)
            throw new ArgumentException($"描述符不匹配当前决策的任何候选（共 {candidates.Count} 个）：{wanted.GetRawText()}");
        return found;
    }

    public static bool JsonEquals(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                var bProps = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var p in b.EnumerateObject()) bProps[p.Name] = p.Value;
                int count = 0;
                foreach (var p in a.EnumerateObject())
                {
                    if (!bProps.TryGetValue(p.Name, out var bv) || !JsonEquals(p.Value, bv)) return false;
                    count++;
                }
                return count == bProps.Count;
            case JsonValueKind.Array:
                if (a.GetArrayLength() != b.GetArrayLength()) return false;
                using (var ea = a.EnumerateArray().GetEnumerator())
                using (var eb = b.EnumerateArray().GetEnumerator())
                {
                    while (ea.MoveNext() && eb.MoveNext())
                        if (!JsonEquals(ea.Current, eb.Current)) return false;
                }
                return true;
            case JsonValueKind.Number:
                return a.GetDouble() == b.GetDouble();
            case JsonValueKind.String:
                return string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal);
            default:
                return true;  // true, false, null: equal kinds are equal values
        }
    }

    private static byte[] Prefix(byte kind, byte[] body)
    {
        var payload = new byte[1 + body.Length];
        payload[0] = kind;
        body.CopyTo(payload, 1);
        return payload;
    }
}
