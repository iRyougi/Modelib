using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Rooms;

namespace Sts2Headless;

/// <summary>
/// Tracks process-lifetime CombatsWon matching reference engine Sts2Headless/Engine/UiFlows.cs:31-47.
/// Read-only subscription: in the GUI client NCombatUi already offers room-end rewards.
/// </summary>
public sealed class UiFlows : IDisposable
{
    private bool _disposed;

    public static int CombatsWon { get; private set; }

    public UiFlows()
    {
        CombatManager.Instance.CombatWon += OnCombatWon;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CombatManager.Instance.CombatWon -= OnCombatWon;
    }

    private static void OnCombatWon(CombatRoom _) => CombatsWon++;
}
