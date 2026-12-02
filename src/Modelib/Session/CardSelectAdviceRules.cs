namespace Modelib.Session;

internal enum NativeCardSelectKind
{
    ChooseACard,
    SimpleGrid,
    CombatPile,
    DeckGeneric,
    DeckUpgrade,
    DeckTransform,
    DeckEnchant,
    HandSimple,
    HandUpgrade,
}

/// <summary>
/// Pure helper rules for read-only native card-selection advice frames (no game/Godot assembly dependency).
/// </summary>
internal static class CardSelectAdviceRules
{
    /// <summary>
    /// Maps native UI highlighted/previewed indices into an in-distribution <c>SelectedIndices</c> list for
    /// <c>RunSession.BuildCardSelectDecision</c> (<c>0 &lt;= Selected.Count &lt; max</c>).
    /// In the GUI client, clicking the <c>max</c>-th card opens a confirmation preview or enables the Confirm button
    /// instead of immediately resolving; dropping the tentative final slot keeps all remaining options (including the
    /// previewed card) scorable as candidates without producing an out-of-distribution <c>selected.Count == max</c> frame.
    /// </summary>
    public static IReadOnlyList<int> NormalizeSelectedIndices(IReadOnlyList<int> rawSelected, int optionsCount, int maxSelect)
    {
        int safeOptions = Math.Max(0, optionsCount);
        int max = Math.Min(Math.Max(0, maxSelect), safeOptions);
        if (max <= 1 || rawSelected.Count == 0)
            return Array.Empty<int>();

        var unique = new List<int>(Math.Min(rawSelected.Count, max));
        var seen = new HashSet<int>();
        foreach (int idx in rawSelected)
        {
            if (idx >= 0 && idx < safeOptions && seen.Add(idx))
                unique.Add(idx);
        }

        if (unique.Count < max)
            return unique;

        return unique.Take(max - 1).ToArray();
    }

    public static string FallbackMethodName(NativeCardSelectKind kind) => kind switch
    {
        NativeCardSelectKind.ChooseACard => "FromChooseACardScreen",
        NativeCardSelectKind.SimpleGrid => "FromSimpleGrid",
        NativeCardSelectKind.CombatPile => "FromCombatPile",
        NativeCardSelectKind.DeckGeneric => "FromDeckGeneric",
        NativeCardSelectKind.DeckUpgrade => "FromDeckForUpgrade",
        NativeCardSelectKind.DeckTransform => "FromDeckForTransformation",
        NativeCardSelectKind.DeckEnchant => "FromDeckForEnchantment",
        NativeCardSelectKind.HandSimple => "FromHand",
        NativeCardSelectKind.HandUpgrade => "FromHandForUpgrade",
        _ => "FromSimpleGrid",
    };

    public static bool IsCompatibleMethod(NativeCardSelectKind kind, string? activeMethod)
    {
        if (string.IsNullOrEmpty(activeMethod))
            return false;
        return kind switch
        {
            NativeCardSelectKind.ChooseACard => activeMethod == "FromChooseACardScreen",
            NativeCardSelectKind.SimpleGrid => activeMethod is "FromSimpleGrid" or "FromSimpleGridForRewards",
            NativeCardSelectKind.CombatPile => activeMethod == "FromCombatPile",
            NativeCardSelectKind.DeckGeneric => activeMethod is "FromDeckGeneric" or "FromDeckForRemoval",
            NativeCardSelectKind.DeckUpgrade => activeMethod == "FromDeckForUpgrade",
            NativeCardSelectKind.DeckTransform => activeMethod == "FromDeckForTransformation",
            NativeCardSelectKind.DeckEnchant => activeMethod == "FromDeckForEnchantment",
            NativeCardSelectKind.HandSimple => activeMethod is "FromHand" or "FromHandForDiscard",
            NativeCardSelectKind.HandUpgrade => activeMethod == "FromHandForUpgrade",
            _ => false,
        };
    }
}
