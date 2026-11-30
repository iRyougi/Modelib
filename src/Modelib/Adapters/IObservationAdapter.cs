using System.Text.Json;
using Sts2Headless;

namespace Modelib.Adapters;

/// <summary>
/// An observation adapter turns the current decision (and the live game objects behind it) into the bytes one model
/// family expects. The core owns decision detection, the canonical candidates (<see cref="Decision"/>, AlphaDefect
/// numbering, frozen as Modelib decision v1) and their execution; adapters only encode.
/// Third-party adapters are .NET assemblies in <c>mods/Modelib/adapters/</c> or declared via <c>"modelib_adapter"</c>
/// in an enabled game mod's manifest, with a public parameterless type implementing this interface. Encoders may only
/// use what the player can see on screen (proposal §1.1); the core cannot enforce that for plugins, so competition mode
/// loads only allow-listed plugin assemblies.
/// </summary>
public interface IObservationAdapter
{
    /// <summary>Stable id used in hello, e.g. "alphadefect".</summary>
    string Id { get; }

    /// <summary>Version of the encoding (e.g. the upstream commit it was taken from).</summary>
    string Version { get; }

    /// <summary>Static description for hello and status (formats, verification level, parameters).</summary>
    IReadOnlyDictionary<string, object?> Describe();

    /// <summary>Validates the hello adapter parameters and returns an encoder; throws ArgumentException / NotSupportedException.</summary>
    IObservationEncoder Open(JsonElement adapterParams);
}

/// <summary>A configured adapter for one connection. All calls happen on the game's main thread.</summary>
public interface IObservationEncoder
{
    /// <summary>Distinguishes configurations in the reset de-duplication key and in receipts.</summary>
    string Fingerprint { get; }

    /// <summary>The resolved configuration, echoed in the hello reply.</summary>
    IReadOnlyDictionary<string, object?> Info { get; }

    /// <summary>Called once per reset, before the run starts.</summary>
    void OnReset();

    /// <summary>Encodes one decision; runs inside the core's encoding write guard.</summary>
    byte[] Encode(RunSession run, Decision decision);
}
