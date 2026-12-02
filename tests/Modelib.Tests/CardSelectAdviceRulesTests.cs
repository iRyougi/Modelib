using Modelib.Session;

namespace Modelib.Tests;

public sealed class CardSelectAdviceRulesTests
{
    [Theory]
    [InlineData(new int[] { }, 5, 1, new int[] { })]
    [InlineData(new[] { 2 }, 5, 1, new int[] { })]          // single-select previewing card 2 -> empty so all 5 options remain scorable
    [InlineData(new[] { 1 }, 5, 2, new[] { 1 })]            // multi-select 1 of 2 picked -> keep [1]
    [InlineData(new[] { 1, 3 }, 5, 2, new[] { 1 })]         // multi-select 2 of 2 awaiting confirm -> drop tentative final slot so [3] stays scorable
    [InlineData(new[] { 4, 1, 4, -1, 9, 2 }, 5, 3, new[] { 4, 1 })]
    [InlineData(new[] { 0, 1 }, 2, 5, new[] { 0 })]         // maxSelect > optionsCount clamps max to optionsCount (2)
    [InlineData(new[] { 0 }, 0, 1, new int[] { })]
    public void NormalizeSelectedIndices_KeepsSelectedStrictlyBelowEffectiveMax(
        int[] raw, int optionsCount, int maxSelect, int[] expected)
    {
        var actual = CardSelectAdviceRules.NormalizeSelectedIndices(raw, optionsCount, maxSelect);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("ChooseACard", "FromChooseACardScreen", true)]
    [InlineData("ChooseACard", "FromHand", false)]
    [InlineData("SimpleGrid", "FromSimpleGrid", true)]
    [InlineData("SimpleGrid", "FromSimpleGridForRewards", true)]
    [InlineData("CombatPile", "FromCombatPile", true)]
    [InlineData("DeckGeneric", "FromDeckGeneric", true)]
    [InlineData("DeckGeneric", "FromDeckForRemoval", true)]
    [InlineData("DeckUpgrade", "FromDeckForUpgrade", true)]
    [InlineData("DeckTransform", "FromDeckForTransformation", true)]
    [InlineData("DeckEnchant", "FromDeckForEnchantment", true)]
    [InlineData("HandSimple", "FromHand", true)]
    [InlineData("HandSimple", "FromHandForDiscard", true)]
    [InlineData("HandSimple", "FromHandForUpgrade", false)]
    [InlineData("HandUpgrade", "FromHandForUpgrade", true)]
    public void MethodMatchingAndFallbacks_AlignWithCardSelectCmd(
        string kindName, string activeMethod, bool expectedCompatible)
    {
        var kind = Enum.Parse<NativeCardSelectKind>(kindName);
        Assert.Equal(expectedCompatible, CardSelectAdviceRules.IsCompatibleMethod(kind, activeMethod));
        string fallback = CardSelectAdviceRules.FallbackMethodName(kind);
        Assert.True(CardSelectAdviceRules.IsCompatibleMethod(kind, fallback), $"fallback {fallback} must be compatible with {kind}");
    }
}
