using System.Text.Json.Nodes;
using Json.Schema;

namespace Modelib.Tests;

public sealed class VisibleStateSchemaTests
{
    private static string SpecDir => Path.Combine(AppContext.BaseDirectory, "spec");

    /// <summary>
    /// The visible_state/1 schema accepts the live samples (one per decision kind, recorded from a real run) and refuses
    /// a frame that carries a key it does not list (e.g. an RNG field) or drops a required field.
    /// </summary>
    [Fact]
    public void Schema_AcceptsLiveSamples_RefusesUnlistedOrMissingFields()
    {
        var schema = JsonSchema.FromFile(Path.Combine(SpecDir, "visible_state.v1.schema.json"));
        var options = new EvaluationOptions { OutputFormat = OutputFormat.List };
        var samples = JsonNode.Parse(File.ReadAllText(Path.Combine(SpecDir, "examples", "visible_state.v1.samples.json")))!.AsArray();
        Assert.True(samples.Count >= 5, "samples cover several decision kinds");
        foreach (var sample in samples)
        {
            var result = schema.Evaluate(sample, options);
            Assert.True(result.IsValid, $"{sample!["decision"]!["kind"]}: " + string.Join("; ",
                result.Details.Where(d => d.HasErrors).SelectMany(d => d.Errors!.Select(e => $"{d.InstanceLocation} {e.Value}")).Take(5)));
        }

        var leaked = samples[0]!.DeepClone();
        leaked["run"]!["rng_state"] = 123;
        Assert.False(schema.Evaluate(leaked, options).IsValid, "an unlisted key (rng_state) must be refused");

        var ordered = samples.First(s => s!["combat"] is JsonObject)!.DeepClone();
        ordered["combat"]!["draw"]!["order"] = new JsonArray(0, 1, 2);
        Assert.False(schema.Evaluate(ordered, options).IsValid, "draw order must be refused");

        var missing = samples[0]!.DeepClone();
        missing.AsObject().Remove("screen");
        Assert.False(schema.Evaluate(missing, options).IsValid, "a missing required field must be refused");

        // 0.8.0 additive optional fields within visible_state/1 must validate cleanly.
        var enriched = samples.First(s => s!["combat"] is JsonObject)!.DeepClone();
        enriched["run"]!["encounter_id"] = "JAW_WORM";
        enriched["run"]!["event_id"] = null;
        enriched["screen"]!["rest_site"] = new JsonObject { ["heal_amount"] = 20, ["nominal_heal"] = 24 };
        enriched["screen"]!["event"] = new JsonObject { ["id"] = "NEOW", ["locked_options"] = new JsonArray() };
        var hand = enriched["combat"]!["hand"]!.AsArray();
        if (hand.Count > 0)
        {
            hand[0]!["type"] = "Attack";
            hand[0]!["rarity"] = "Basic";
            hand[0]!["vars"] = new JsonObject { ["Damage"] = 6.0 };
            hand[0]!["target_damage"] = new JsonObject { ["1"] = 9 };
        }
        var enrichedResult = schema.Evaluate(enriched, options);
        Assert.True(enrichedResult.IsValid, "0.8.0 optional fields must pass schema: " + string.Join("; ",
            enrichedResult.Details.Where(d => d.HasErrors).SelectMany(d => d.Errors!.Select(e => $"{d.InstanceLocation} {e.Value}")).Take(5)));
    }
}
