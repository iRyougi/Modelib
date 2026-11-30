using System.Text.Json;
using Modelib.Protocol;

namespace Modelib.Tests;

public sealed class AdvicePayloadTests
{
    private static IReadOnlyList<JsonElement> SampleCandidates()
    {
        using var doc = JsonDocument.Parse("""
            [
              {"kind":"PlayCard","a":{"t":"card","id":"STRIKE","upgrade":0,"pile":"Hand","pos":0},"b":null,"key":null,"f":[0,0,0],"dup":0},
              {"kind":"EndTurn","a":null,"b":null,"key":null,"f":[0,0,0],"dup":0}
            ]
            """);
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    [Fact]
    public void Parse_AcceptsChoiceScoresValuesCandidateValuesAndMeta()
    {
        var cands = SampleCandidates();
        using var doc = JsonDocument.Parse("""
            {
              "op": "advice",
              "request_id": "a1",
              "choice": {"kind":"EndTurn","a":null,"b":null,"key":null,"f":[0,0,0],"dup":0},
              "scores": [-0.5, 1.25],
              "note": "save energy",
              "values": {"fight_win": 0.72, "value": 0.41},
              "candidate_values": [{"fight_win": 0.60}, {"fight_win": 0.72, "q": 1.1}],
              "meta": {"top_line": ["EndTurn"], "visits": 256}
            }
            """);

        var parsed = AdvicePayload.Parse(doc.RootElement, cands);
        Assert.Equal(1, parsed.ChoiceIndex);
        Assert.Equal(new[] { -0.5, 1.25 }, parsed.Scores);
        Assert.Equal("save energy", parsed.Note);
        Assert.Equal(0.72, parsed.Values!["fight_win"]);
        Assert.Equal(2, parsed.CandidateValues!.Count);
        Assert.Equal(0.60, parsed.CandidateValues[0]!["fight_win"]);
        Assert.Equal(256, parsed.Meta!.Value.GetProperty("visits").GetInt32());
    }

    [Theory]
    [InlineData("""{"request_id":"a1"}""")]                                                                 // empty answer
    [InlineData("""{"request_id":"a1","values":{"fight_win":1.5}}""")]                                      // reserved probability > 1
    [InlineData("""{"request_id":"a1","values":{"run_win":-0.1}}""")]                                       // reserved probability < 0
    [InlineData("""{"request_id":"a1","candidate_values":[{"fight_win":0.5}]}""")]                          // wrong length (1 != 2)
    [InlineData("""{"request_id":"a1","candidate_values":[{"fight_win":1.2}, null]}""")]                    // per-candidate prob > 1
    [InlineData("""{"request_id":"a1","meta":[1,2,3]}""")]                                                  // meta not an object
    [InlineData("""{"request_id":"a1","scores":[1.0]}""")]                                                  // scores wrong length
    public void Parse_RejectsInvalidPayloads(string json)
    {
        var cands = SampleCandidates();
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<ArgumentException>(() => AdvicePayload.Parse(doc.RootElement, cands));
    }

    [Fact]
    public void Parse_RejectsOversizedMeta()
    {
        var cands = SampleCandidates();
        string huge = new string('x', AdvicePayload.MaxMetaBytes + 128);
        using var doc = JsonDocument.Parse("{\"request_id\":\"a1\",\"meta\":{\"blob\":\"" + huge + "\"}}");
        Assert.Throws<ArgumentException>(() => AdvicePayload.Parse(doc.RootElement, cands));
    }
}
