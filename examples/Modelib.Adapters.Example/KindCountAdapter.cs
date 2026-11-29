using System.Text.Json;
using Modelib.Adapters;
using Sts2Headless;

namespace Modelib.Adapters.Example;

/// <summary>
/// Example adapter "example.kind-count": the observation is two bytes, the decision kind and the candidate count.
/// A real adapter would read the run (player, hand, enemies, map, ...) from <see cref="RunSession"/> and must use only
/// what the player can see on screen. The frame header already carries the candidate descriptors.
/// </summary>
public sealed class KindCountAdapter : IObservationAdapter
{
    public string Id => "example.kind-count";
    public string Version => "1";

    public IReadOnlyDictionary<string, object?> Describe() =>
        new Dictionary<string, object?> { ["bytes"] = "[decision kind, candidate count (capped at 255)]" };

    public IObservationEncoder Open(JsonElement adapterParams) => new Encoder();

    private sealed class Encoder : IObservationEncoder
    {
        public string Fingerprint => "example.kind-count@1";
        public IReadOnlyDictionary<string, object?> Info => new Dictionary<string, object?>();
        public void OnReset() { }
        public byte[] Encode(RunSession run, Decision decision) =>
            new[] { (byte)decision.Kind, (byte)Math.Min(decision.Choices.Count, 255) };
    }
}
