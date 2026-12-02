using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using Sts2Headless;

namespace Modelib.Session;

internal sealed record ReadOnlyCardSelectState(
    PendingCardChoice Choice,
    IReadOnlyList<int> SelectedIndices);

/// <summary>
/// Read-only inspector for the game's native GUI card-selection screens and hand-selection mode (Issue #2).
/// Never installs a test selector or mutates UI/model state; builds an ephemeral <see cref="PendingCardChoice"/>
/// and normalized selected-index list so <c>RunSession.BuildReadOnlyCardSelectDecision</c> and observation adapters
/// encode native selections identically to Play mode.
/// </summary>
internal static class NativeCardSelectInspector
{
    private static readonly FieldInfo ChooseCardsField =
        AccessTools.Field(typeof(NChooseACardSelectionScreen), "_cards")
        ?? throw new MissingFieldException(typeof(NChooseACardSelectionScreen).FullName, "_cards");

    private static readonly FieldInfo ChooseCanSkipField =
        AccessTools.Field(typeof(NChooseACardSelectionScreen), "_canSkip")
        ?? throw new MissingFieldException(typeof(NChooseACardSelectionScreen).FullName, "_canSkip");

    private static readonly FieldInfo ChooseScreenCompleteField =
        AccessTools.Field(typeof(NChooseACardSelectionScreen), "_screenComplete")
        ?? throw new MissingFieldException(typeof(NChooseACardSelectionScreen).FullName, "_screenComplete");

    private static readonly FieldInfo ChooseCardSelectedField =
        AccessTools.Field(typeof(NChooseACardSelectionScreen), "_cardSelected")
        ?? throw new MissingFieldException(typeof(NChooseACardSelectionScreen).FullName, "_cardSelected");

    private static readonly FieldInfo ChooseTcsField =
        AccessTools.Field(typeof(NChooseACardSelectionScreen), "_completionSource")
        ?? throw new MissingFieldException(typeof(NChooseACardSelectionScreen).FullName, "_completionSource");

    private static readonly FieldInfo ChooseCardRowField =
        AccessTools.Field(typeof(NChooseACardSelectionScreen), "_cardRow")
        ?? throw new MissingFieldException(typeof(NChooseACardSelectionScreen).FullName, "_cardRow");

    private static readonly FieldInfo GridScreenGridField =
        AccessTools.Field(typeof(NCardGridSelectionScreen), "_grid")
        ?? throw new MissingFieldException(typeof(NCardGridSelectionScreen).FullName, "_grid");

    private static readonly FieldInfo GridScreenCardsField =
        AccessTools.Field(typeof(NCardGridSelectionScreen), "_cards")
        ?? throw new MissingFieldException(typeof(NCardGridSelectionScreen).FullName, "_cards");

    private static readonly FieldInfo GridScreenTcsField =
        AccessTools.Field(typeof(NCardGridSelectionScreen), "_completionSource")
        ?? throw new MissingFieldException(typeof(NCardGridSelectionScreen).FullName, "_completionSource");

    private static readonly FieldInfo DeckEnchantModelField =
        AccessTools.Field(typeof(NDeckEnchantSelectScreen), "_enchantment")
        ?? throw new MissingFieldException(typeof(NDeckEnchantSelectScreen).FullName, "_enchantment");

    private static readonly FieldInfo HandPrefsField =
        AccessTools.Field(typeof(NPlayerHand), "_prefs")
        ?? throw new MissingFieldException(typeof(NPlayerHand).FullName, "_prefs");

    private static readonly FieldInfo HandSelectedCardsField =
        AccessTools.Field(typeof(NPlayerHand), "_selectedCards")
        ?? throw new MissingFieldException(typeof(NPlayerHand).FullName, "_selectedCards");

    private static readonly FieldInfo HandSelectionTcsField =
        AccessTools.Field(typeof(NPlayerHand), "_selectionCompletionSource")
        ?? throw new MissingFieldException(typeof(NPlayerHand).FullName, "_selectionCompletionSource");

    private static readonly FieldInfo HandSelectionFilterField =
        AccessTools.Field(typeof(NPlayerHand), "_currentSelectionFilter")
        ?? throw new MissingFieldException(typeof(NPlayerHand).FullName, "_currentSelectionFilter");

    private static readonly ConcurrentDictionary<Type, (FieldInfo? Prefs, FieldInfo? Selected)> SubclassFieldsCache = new();

    public static bool IsCardSelectOverlay(IOverlayScreen overlay) =>
        overlay is NChooseACardSelectionScreen or NCardGridSelectionScreen;

    public static bool TryInspectOverlay(
        IOverlayScreen overlay,
        out ReadOnlyCardSelectState? state,
        out string notReadyReason)
    {
        switch (overlay)
        {
            case NChooseACardSelectionScreen chooseScreen:
                return TryInspectChooseACard(chooseScreen, out state, out notReadyReason);
            case NCardGridSelectionScreen gridScreen:
                return TryInspectGridScreen(gridScreen, out state, out notReadyReason);
            default:
                state = null;
                notReadyReason = $"unsupported card select overlay: {overlay.GetType().Name}";
                return false;
        }
    }

    private static bool TryInspectChooseACard(
        NChooseACardSelectionScreen screen,
        out ReadOnlyCardSelectState? state,
        out string notReadyReason)
    {
        state = null;
        if (!screen.IsNodeReady())
        {
            notReadyReason = "NChooseACardSelectionScreen not ready";
            return false;
        }
        if ((bool)ChooseScreenCompleteField.GetValue(screen)! || (bool)ChooseCardSelectedField.GetValue(screen)!)
        {
            notReadyReason = "NChooseACardSelectionScreen completed";
            return false;
        }
        var tcs = (TaskCompletionSource<IEnumerable<CardModel>>?)ChooseTcsField.GetValue(screen);
        if (tcs == null || tcs.Task.IsCompleted)
        {
            notReadyReason = "NChooseACardSelectionScreen task completed";
            return false;
        }
        if (ChooseCardRowField.GetValue(screen) is not Godot.Control row || !row.IsNodeReady())
        {
            notReadyReason = "NChooseACardSelectionScreen card row not ready";
            return false;
        }
        var cards = (IReadOnlyList<CardModel>?)ChooseCardsField.GetValue(screen);
        if (cards == null || cards.Count == 0)
        {
            notReadyReason = "NChooseACardSelectionScreen cards empty";
            return false;
        }

        bool canSkip = (bool)ChooseCanSkipField.GetValue(screen)!;
        int min = canSkip ? 0 : 1;
        var info = ResolveSelectInfo(
            NativeCardSelectKind.ChooseACard,
            promptTable: null,
            promptKey: null,
            enchantment: null);
        var options = cards.ToList();
        var choice = new PendingCardChoice(options, Math.Min(min, options.Count), 1, cancelable: false, info);
        state = new ReadOnlyCardSelectState(choice, Array.Empty<int>());
        notReadyReason = string.Empty;
        return true;
    }

    private static bool TryInspectGridScreen(
        NCardGridSelectionScreen screen,
        out ReadOnlyCardSelectState? state,
        out string notReadyReason)
    {
        state = null;
        if (!screen.IsNodeReady())
        {
            notReadyReason = $"{screen.GetType().Name} not ready";
            return false;
        }
        var tcs = (TaskCompletionSource<IEnumerable<CardModel>>?)GridScreenTcsField.GetValue(screen);
        if (tcs == null || tcs.Task.IsCompleted)
        {
            notReadyReason = $"{screen.GetType().Name} completed";
            return false;
        }
        if (GridScreenGridField.GetValue(screen) is not NCardGrid grid || !grid.IsNodeReady())
        {
            notReadyReason = $"{screen.GetType().Name} grid not ready";
            return false;
        }

        // NCardGrid.SortedCards holds the exact displayed card order (already sorted by Rarity+Alphabet for PileType.Draw,
        // so draw-pile order is never leaked; NCombatPileCardSelectScreen leaves base._cards empty and populates _grid).
        IReadOnlyList<CardModel> gridCards = grid.SortedCards;
        if (gridCards.Count == 0 && screen is not NCombatPileCardSelectScreen)
        {
            if (GridScreenCardsField.GetValue(screen) is IReadOnlyList<CardModel> fallback && fallback.Count > 0)
                gridCards = fallback;
        }
        if (gridCards.Count == 0)
        {
            notReadyReason = $"{screen.GetType().Name} options empty";
            return false;
        }

        var (prefsField, selectedField) = SubclassFieldsCache.GetOrAdd(
            screen.GetType(),
            static t => (AccessTools.Field(t, "_prefs"), AccessTools.Field(t, "_selectedCards")));
        if (prefsField == null)
        {
            notReadyReason = $"{screen.GetType().Name} missing _prefs";
            return false;
        }

        var prefs = (CardSelectorPrefs)prefsField.GetValue(screen)!;
        var selectedCards = selectedField?.GetValue(screen) as IEnumerable<CardModel>;

        NativeCardSelectKind kind = screen switch
        {
            NSimpleCardSelectScreen => NativeCardSelectKind.SimpleGrid,
            NCombatPileCardSelectScreen => NativeCardSelectKind.CombatPile,
            NDeckCardSelectScreen => NativeCardSelectKind.DeckGeneric,
            NDeckUpgradeSelectScreen => NativeCardSelectKind.DeckUpgrade,
            NDeckTransformSelectScreen => NativeCardSelectKind.DeckTransform,
            NDeckEnchantSelectScreen => NativeCardSelectKind.DeckEnchant,
            _ => NativeCardSelectKind.SimpleGrid,
        };
        EnchantmentModel? enchantment = screen is NDeckEnchantSelectScreen encScreen
            ? (EnchantmentModel?)DeckEnchantModelField.GetValue(encScreen)
            : null;

        var options = gridCards.ToList();
        var rawSelected = MapSelectedIndices(options, selectedCards);
        var normalizedSelected = CardSelectAdviceRules.NormalizeSelectedIndices(rawSelected, options.Count, prefs.MaxSelect);
        var info = ResolveSelectInfo(
            kind,
            prefs.Prompt?.LocTable,
            prefs.Prompt?.LocEntryKey,
            enchantment);
        var choice = new PendingCardChoice(options, prefs.MinSelect, prefs.MaxSelect, prefs.Cancelable, info);
        state = new ReadOnlyCardSelectState(choice, normalizedSelected);
        notReadyReason = string.Empty;
        return true;
    }

    public static bool TryInspectHand(
        NPlayerHand hand,
        Player me,
        out ReadOnlyCardSelectState? state,
        out string notReadyReason)
    {
        state = null;
        if (!hand.IsNodeReady() || !hand.IsInCardSelection)
        {
            notReadyReason = "NPlayerHand not in card selection";
            return false;
        }
        var tcs = (TaskCompletionSource<IEnumerable<CardModel>>?)HandSelectionTcsField.GetValue(hand);
        if (tcs == null || tcs.Task.IsCompleted)
        {
            notReadyReason = "NPlayerHand selection task not active";
            return false;
        }

        bool isUpgrade = hand.CurrentMode == NPlayerHand.Mode.UpgradeSelect;
        var prefs = (CardSelectorPrefs)HandPrefsField.GetValue(hand)!;
        var filter = (Func<CardModel, bool>?)HandSelectionFilterField.GetValue(hand);
        var handPile = PileType.Hand.GetPile(me).Cards;
        var options = (filter == null ? handPile : handPile.Where(filter)).ToList();
        if (options.Count == 0)
        {
            notReadyReason = "NPlayerHand selection options empty";
            return false;
        }

        var selectedList = (IReadOnlyList<CardModel>?)HandSelectedCardsField.GetValue(hand);
        var rawSelected = MapSelectedIndices(options, selectedList);
        int minSelect = isUpgrade ? 1 : prefs.MinSelect;
        int maxSelect = isUpgrade ? 1 : prefs.MaxSelect;
        bool cancelable = !isUpgrade && prefs.Cancelable;
        var normalizedSelected = CardSelectAdviceRules.NormalizeSelectedIndices(rawSelected, options.Count, maxSelect);

        var kind = isUpgrade ? NativeCardSelectKind.HandUpgrade : NativeCardSelectKind.HandSimple;
        string? promptTable = prefs.Prompt?.LocTable ?? (isUpgrade ? "gameplay_ui" : null);
        string? promptKey = prefs.Prompt?.LocEntryKey ?? (isUpgrade ? "CHOOSE_CARD_UPGRADE_HEADER" : null);
        var info = ResolveSelectInfo(kind, promptTable, promptKey, enchantment: null);

        var choice = new PendingCardChoice(options, minSelect, maxSelect, cancelable, info);
        state = new ReadOnlyCardSelectState(choice, normalizedSelected);
        notReadyReason = string.Empty;
        return true;
    }

    private static List<int> MapSelectedIndices(List<CardModel> options, IEnumerable<CardModel>? selectedCards)
    {
        var indices = new List<int>();
        if (selectedCards == null)
            return indices;
        foreach (var card in selectedCards)
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (ReferenceEquals(options[i], card))
                {
                    indices.Add(i);
                    break;
                }
            }
        }
        return indices;
    }

    private static SelectInfo ResolveSelectInfo(
        NativeCardSelectKind kind,
        string? promptTable,
        string? promptKey,
        EnchantmentModel? enchantment)
    {
        var active = LiveHooks.ActiveCardSelectInfo;
        if (active != null && CardSelectAdviceRules.IsCompatibleMethod(kind, active.Method))
        {
            return new SelectInfo(
                active.PromptTable ?? promptTable,
                active.PromptKey ?? promptKey,
                active.Method,
                active.Enchantment ?? enchantment,
                active.Source ?? AgentCardSelector.UsingPotion);
        }

        return new SelectInfo(
            promptTable,
            promptKey,
            CardSelectAdviceRules.FallbackMethodName(kind),
            enchantment,
            AgentCardSelector.UsingPotion);
    }
}
