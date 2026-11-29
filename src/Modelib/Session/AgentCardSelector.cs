using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.TestSupport;

namespace Sts2Headless;

/// <summary>
/// Visible card-selection prompt metadata captured by LiveHooks from CardSelectCmd calls.
/// Corresponds to Sts2Headless/AgentCardSelector.cs:13-14 (commit f77831b).
/// </summary>
public sealed record SelectInfo(
    string? PromptTable,
    string? PromptKey,
    string Method,
    EnchantmentModel? Enchantment,
    AbstractModel? Source = null);

/// <summary>
/// Pending "choose min..max cards from Options" decision suspended via TaskCompletionSource.
/// Corresponds to Sts2Headless/AgentCardSelector.cs:16-27 (commit f77831b).
/// </summary>
public sealed class PendingCardChoice(
    IReadOnlyList<CardModel> options,
    int min,
    int max,
    bool cancelable,
    SelectInfo? info = null)
{
    public SelectInfo? Info { get; } = info;
    public IReadOnlyList<CardModel> Options { get; } = options;
    public int Min { get; } = min;
    public int Max { get; } = max;
    public bool Cancelable { get; } = cancelable;

    internal readonly TaskCompletionSource<IEnumerable<CardModel>> Tcs = new();

    public void Resolve(IEnumerable<int> indices) =>
        Tcs.TrySetResult(indices.Select(i => Options[i]).ToList());

    internal void Cancel() =>
        Tcs.TrySetCanceled();
}

/// <summary>
/// Bottom-of-stack card selector installed via CardSelectorStack.SetTestSelector during a live session.
/// Gameplay selectors pushed onto a player's stack (e.g. WhisperingEarring, VakuuCardSelector) remain above it.
/// Corresponds to Sts2Headless/AgentCardSelector.cs:32-64 (commit f77831b).
/// </summary>
public sealed class AgentCardSelector : ICardSelector
{
    public PendingCardChoice? Pending { get; private set; }

    public static int? NextMinSelect { get; set; }

    public static bool NextCancelable { get; set; }

    public static SelectInfo? NextInfo { get; set; }

    public static PotionModel? UsingPotion { get; set; }

    public static void ResetStaticTrackers()
    {
        NextMinSelect = null;
        NextCancelable = false;
        NextInfo = null;
        UsingPotion = null;
    }

    public async Task<IEnumerable<CardModel>> GetSelectedCards(
        IEnumerable<CardModel> options,
        int minSelect,
        int maxSelect)
    {
        var list = options.ToList();
        if (NextMinSelect is { } min)
        {
            minSelect = Math.Min(min, list.Count);
            NextMinSelect = null;
        }

        var p = new PendingCardChoice(list, minSelect, maxSelect, NextCancelable, NextInfo);
        NextCancelable = false;
        NextInfo = null;
        Pending = p;
        try
        {
            return await p.Tcs.Task;
        }
        finally
        {
            if (ReferenceEquals(Pending, p))
                Pending = null;
        }
    }

    // Card rewards in the GUI client (TestMode.IsOn == false) go through NCardRewardSelectionScreen, not GetSelectedCardReward.
    public CardRewardSelection GetSelectedCardReward(
        IReadOnlyList<CardCreationResult> options,
        IReadOnlyList<CardRewardAlternative> alternatives) => default;
}
