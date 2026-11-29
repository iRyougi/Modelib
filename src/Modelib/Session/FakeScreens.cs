using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;

namespace Sts2Headless;

/// <summary>
/// Exposes active CrystalSphereMinigame read by Observation.cs:119, Obs/Candidates.cs:44, and Obs/Events.cs:224.
/// Corresponds to Sts2Headless/FakeScreens.cs:50, 62 (commit f77831b).
/// </summary>
public static class FakeScreens
{
    public static CrystalSphereMinigame? CrystalSphere { get; internal set; }

    public static void Reset()
    {
        CrystalSphere = null;
    }
}
