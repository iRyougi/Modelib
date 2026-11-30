using System.Text;
using System.Text.Json;

namespace Modelib.Protocol;

/// <summary>
/// Pure validation and parsing for <c>advice</c> answers (no game or Godot types, linked by Modelib.Tests).
/// </summary>
public static class AdvicePayload
{
    public const int MaxValues = 16;
    public const int MaxMetaBytes = 65_536;

    public sealed record ParsedAnswer(
        int? ChoiceIndex,
        JsonElement? Choice,
        double[]? Scores,
        string? Note,
        Dictionary<string, double>? Values,
        List<Dictionary<string, double>?>? CandidateValues,
        JsonElement? Meta);

    public static ParsedAnswer Parse(JsonElement root, IReadOnlyList<JsonElement> candidates)
    {
        int? choiceIndex = null;
        JsonElement? choice = null;
        if (root.TryGetProperty("choice", out var c) && c.ValueKind != JsonValueKind.Null)
        {
            choiceIndex = ProtocolV1.MatchDescriptor(candidates, c);
            choice = candidates[choiceIndex.Value];
        }

        double[]? scores = null;
        if (root.TryGetProperty("scores", out var sc) && sc.ValueKind != JsonValueKind.Null)
        {
            if (sc.ValueKind != JsonValueKind.Array || sc.GetArrayLength() != candidates.Count)
                throw new ArgumentException($"scores 必须是长度为 {candidates.Count}（候选数）的数组。");
            scores = sc.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Number && double.IsFinite(e.GetDouble())
                ? e.GetDouble()
                : throw new ArgumentException("scores 只能包含有限数字。")).ToArray();
        }

        string? note = null;
        if (root.TryGetProperty("note", out var n) && n.ValueKind != JsonValueKind.Null)
            note = n.ValueKind == JsonValueKind.String ? n.GetString() : throw new ArgumentException("note 必须是字符串。");

        var values = ParseValues(root);
        var candidateValues = ParseCandidateValues(root, candidates.Count);
        var meta = ParseMeta(root);

        if (choice == null && scores == null && note == null && values == null && candidateValues == null && meta == null)
            throw new ArgumentException("advice 至少要给 choice、scores、note、values、candidate_values、meta 中的一项。");

        return new ParsedAnswer(choiceIndex, choice, scores, note, values, candidateValues, meta);
    }

    public static Dictionary<string, double>? ParseValues(JsonElement root) =>
        root.TryGetProperty("values", out var v) && v.ValueKind != JsonValueKind.Null
            ? ParseValuesObject(v, "values")
            : null;

    public static List<Dictionary<string, double>?>? ParseCandidateValues(JsonElement root, int expectedCount)
    {
        if (!root.TryGetProperty("candidate_values", out var cv) || cv.ValueKind == JsonValueKind.Null) return null;
        if (cv.ValueKind != JsonValueKind.Array || cv.GetArrayLength() != expectedCount)
            throw new ArgumentException($"candidate_values 必须是长度为 {expectedCount}（候选数）的数组。");
        var list = new List<Dictionary<string, double>?>(expectedCount);
        int i = 0;
        foreach (var item in cv.EnumerateArray())
        {
            list.Add(item.ValueKind == JsonValueKind.Null ? null : ParseValuesObject(item, $"candidate_values[{i}]"));
            i++;
        }
        return list;
    }

    public static JsonElement? ParseMeta(JsonElement root)
    {
        if (!root.TryGetProperty("meta", out var m) || m.ValueKind == JsonValueKind.Null) return null;
        if (m.ValueKind != JsonValueKind.Object) throw new ArgumentException("meta 必须是 JSON 对象。");
        if (Encoding.UTF8.GetByteCount(m.GetRawText()) > MaxMetaBytes)
            throw new ArgumentException($"meta 超过上限（{MaxMetaBytes} 字节）。");
        return m.Clone();
    }

    private static Dictionary<string, double>? ParseValuesObject(JsonElement v, string label)
    {
        if (v.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{label} 必须是对象（名字 → 数字）。");
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var e in v.EnumerateObject())
        {
            if (e.Name.Length is 0 or > 32) throw new ArgumentException($"{label} 的名字长度须为 1-32：{e.Name}");
            if (e.Value.ValueKind != JsonValueKind.Number || !double.IsFinite(e.Value.GetDouble()))
                throw new ArgumentException($"{label}.{e.Name} 必须是有限数字。");
            double x = e.Value.GetDouble();
            if (e.Name is "run_win" or "fight_win" && x is < 0 or > 1)
                throw new ArgumentException($"{label}.{e.Name} 是概率，必须在 0 到 1 之间，收到 {x}。");
            values[e.Name] = x;
            if (values.Count > MaxValues) throw new ArgumentException($"{label} 最多 {MaxValues} 项。");
        }
        return values.Count == 0 ? null : values;
    }
}
