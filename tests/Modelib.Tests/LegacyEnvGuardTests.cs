using System.Collections;

namespace Modelib.Tests;

public sealed class LegacyEnvGuardTests
{
    /// <summary>
    /// Every pre-rename name maps to the name the bridge, launchers and drivers now read, and a set legacy variable
    /// always yields an error (a silently ignored ADPORT_LIVE_COMPETITION=1 would drop competition mode).
    /// </summary>
    [Theory]
    [InlineData("ADPORT_LIVE_PORT", "MODELIB_PORT")]
    [InlineData("ADPORT_LIVE_COMPETITION", "MODELIB_COMPETITION")]
    [InlineData("ADPORT_LIVE_EXPECTED_HOME", "MODELIB_EXPECTED_HOME")]
    [InlineData("ADPORT_LIVE_CATALOG_DIR", "MODELIB_AD_CATALOG_DIR")]
    [InlineData("ADPORT_PUBLIC_ENGINE", "(none: unset it, the encoder is vendored)")]
    [InlineData("ADPORT_LIVE_", null)]
    [InlineData("MODELIB_PORT", null)]
    [InlineData("STS2_GAME_ASSEMBLIES", null)]
    public void Replacement_MapsLegacyNamesAndFailsClosed(string name, string? expected)
    {
        Assert.Equal(expected, LegacyEnvGuard.Replacement(name));

        var env = new Hashtable { [name] = "1", ["PATH"] = "x" };
        string? error = LegacyEnvGuard.Check(env);
        if (expected is null)
            Assert.Null(error);
        else
            Assert.Contains($"{name} -> {expected}", error);
    }
}
