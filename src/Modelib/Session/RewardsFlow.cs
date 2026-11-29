using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Headless;

/// <summary>
/// Represents an active NRewardsScreen choice in the live client.
/// Corresponds to Sts2Headless/Engine/RewardsFlow.cs:8-24 (commit f77831b).
/// </summary>
public sealed class PendingRewards(RewardsSet set, HashSet<Reward> attempted)
{
    public RewardsSet Set { get; } = set;

    internal HashSet<Reward> AttemptedSet { get; } = attempted;

    // Corresponds to Sts2Headless/Engine/RewardsFlow.cs:15-18 (PendingRewards.Available)
    public List<Reward> Available => Set.Rewards
        .Where(r => !r.SuccessfullySelected && !AttemptedSet.Contains(r))
        .Where(r => r is not PotionReward || Set.Player.HasOpenPotionSlots)
        .ToList();

    // Corresponds to Sts2Headless/Engine/RewardsFlow.cs:20 (PendingRewards.IsTerminal)
    public bool IsTerminal => Set.Room is CombatRoom;
}

/// <summary>
/// Live-client adapter for RewardsFlow state and NRewardsScreen button lifecycle.
/// Tracks claim tasks per RewardsSet (preventing outer suspended rewards such as NeowsBones -> LostCoffer
/// from blocking nested child NRewardsScreens) and verifies SuccessfullySelected on auto-claims.
/// Corresponds to Sts2Headless/Engine/RewardsFlow.cs:31-131 (commit f77831b).
/// </summary>
public static class RewardsFlow
{
    private sealed class SetClaimTasks
    {
        public Task? AutoClaimTask;
        public Task? ManualClaimTask;
    }

    private sealed record ActiveClaimEntry(RewardsSet Set, Reward Choice, IReadOnlySet<Reward> Attempted);

    private static readonly FieldInfo RewardsScreenSetField =
        AccessTools.Field(typeof(NRewardsScreen), "_rewardsSet")
        ?? throw new MissingFieldException(typeof(NRewardsScreen).FullName, "_rewardsSet");

    private static readonly FieldInfo RewardsScreenButtonsField =
        AccessTools.Field(typeof(NRewardsScreen), "_rewardButtons")
        ?? throw new MissingFieldException(typeof(NRewardsScreen).FullName, "_rewardButtons");

    private static readonly FieldInfo RewardsScreenProceedBtnField =
        AccessTools.Field(typeof(NRewardsScreen), "_proceedButton")
        ?? throw new MissingFieldException(typeof(NRewardsScreen).FullName, "_proceedButton");

    private static readonly MethodInfo RewardsScreenProceedMethod =
        AccessTools.Method(typeof(NRewardsScreen), "OnProceedButtonPressed")
        ?? throw new MissingMethodException(typeof(NRewardsScreen).FullName, "OnProceedButtonPressed");

    private static readonly FieldInfo LinkedContainerField =
        AccessTools.Field(typeof(NLinkedRewardSet), "_rewardContainer")
        ?? throw new MissingFieldException(typeof(NLinkedRewardSet).FullName, "_rewardContainer");

    private static readonly MethodInfo RewardButtonGetRewardMethod =
        AccessTools.Method(typeof(NRewardButton), "GetReward")
        ?? throw new MissingMethodException(typeof(NRewardButton).FullName, "GetReward");

    private static readonly Dictionary<RewardsSet, HashSet<Reward>> AttemptedBySet = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<RewardsSet, SetClaimTasks> ClaimTasksBySet = new(ReferenceEqualityComparer.Instance);
    private static readonly List<ActiveClaimEntry> ActiveClaims = new();
    private static readonly HashSet<RewardsSet> DismissedSets = new(ReferenceEqualityComparer.Instance);
    private static HashSet<string> _noDownside = new(StringComparer.Ordinal);

    public static bool AutoGold = true;
    public static bool AutoRelics = true;

    public static PendingRewards? Pending { get; internal set; }

    public static RewardsSet? ActiveSet => ActiveClaims.Count > 0 ? ActiveClaims[^1].Set : null;

    public static Reward? ActiveChoice => ActiveClaims.Count > 0 ? ActiveClaims[^1].Choice : null;

    public static IReadOnlySet<Reward>? ActiveAttempted => ActiveClaims.Count > 0 ? ActiveClaims[^1].Attempted : null;

    internal static bool IsSetClaimBusy(RewardsSet set)
    {
        if (!ClaimTasksBySet.TryGetValue(set, out var state))
            return false;
        return (state.AutoClaimTask is { IsCompleted: false }) || (state.ManualClaimTask is { IsCompleted: false });
    }

    internal static string? ConsumeTaskFault()
    {
        foreach (var kv in ClaimTasksBySet)
        {
            var state = kv.Value;
            if (state.AutoClaimTask is { IsFaulted: true } af)
            {
                string msg = $"自动领取奖励失败：{af.Exception!.GetBaseException().Message}";
                state.AutoClaimTask = null;
                return msg;
            }
            if (state.AutoClaimTask is { IsCanceled: true })
            {
                state.AutoClaimTask = null;
                return "自动领取奖励任务被意外取消。";
            }
            if (state.AutoClaimTask is { IsCompletedSuccessfully: true })
                state.AutoClaimTask = null;

            if (state.ManualClaimTask is { IsFaulted: true } mf)
            {
                string msg = $"手动领取奖励失败：{mf.Exception!.GetBaseException().Message}";
                state.ManualClaimTask = null;
                return msg;
            }
            if (state.ManualClaimTask is { IsCanceled: true })
            {
                state.ManualClaimTask = null;
                return "手动领取奖励任务被意外取消。";
            }
            if (state.ManualClaimTask is { IsCompletedSuccessfully: true })
                state.ManualClaimTask = null;
        }

        return null;
    }

    internal static bool IsProceedButtonEnabled(NRewardsScreen screen) =>
        RewardsScreenProceedBtnField.GetValue(screen) is NProceedButton { IsEnabled: true };

    public static void LoadNoDownside(string filePath)
    {
        if (!File.Exists(filePath))
        {
            Log.Warn($"[Modelib] 找不到无负面遗物名单 {filePath}，将不自动领取遗物。");
            _noDownside = new HashSet<string>(StringComparer.Ordinal);
            return;
        }

        _noDownside = File.ReadAllLines(filePath)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToHashSet(StringComparer.Ordinal);
    }

    // Corresponds to Sts2Headless/Engine/RewardsFlow.cs:75
    public static bool IsNoDownside(RelicModel? r) =>
        r != null && _noDownside.Contains(r.Id.Entry);

    // Corresponds to Sts2Headless/Engine/RewardsFlow.cs:44-45
    public static IEnumerable<Reward> Unclaimed(RewardsSet set, IReadOnlySet<Reward>? attempted, Reward? except) =>
        set.Rewards.Where(r => !r.SuccessfullySelected && r != except && (attempted == null || !attempted.Contains(r)));

    public static void Reset()
    {
        Pending = null;
        ActiveClaims.Clear();
        ClaimTasksBySet.Clear();
        AttemptedBySet.Clear();
        DismissedSets.Clear();
    }

    internal static RewardsSet GetRewardsSet(NRewardsScreen screen) =>
        (RewardsSet)RewardsScreenSetField.GetValue(screen)!;

    internal static HashSet<Reward> GetOrCreateAttempted(RewardsSet set)
    {
        if (!AttemptedBySet.TryGetValue(set, out var attempted))
        {
            attempted = new HashSet<Reward>();
            AttemptedBySet[set] = attempted;
        }
        return attempted;
    }

    private static SetClaimTasks GetOrCreateClaimTasks(RewardsSet set)
    {
        if (!ClaimTasksBySet.TryGetValue(set, out var state))
        {
            state = new SetClaimTasks();
            ClaimTasksBySet[set] = state;
        }
        return state;
    }

    internal static bool IsDismissed(RewardsSet set) => DismissedSets.Contains(set);

    internal static void MarkDismissed(RewardsSet set) => DismissedSets.Add(set);

    /// <summary>
    /// Advances non-terminal completion or AutoGold / AutoRelics on the given NRewardsScreen before exposing DecisionKind.Rewards.
    /// Scoped strictly to this NRewardsScreen's RewardsSet so outer suspended rewards never block inner child reward screens.
    /// Verifies SuccessfullySelected == true after auto-claim button invocation completes.
    /// Corresponds to Sts2Headless/Engine/RewardsFlow.cs:89-107.
    /// </summary>
    internal static bool TryStepAutoRewards(NRewardsScreen screen)
    {
        var set = GetRewardsSet(screen);
        if (IsSetClaimBusy(set))
            return true;

        var attempted = GetOrCreateAttempted(set);
        var claimState = GetOrCreateClaimTasks(set);
        var sync = RunManager.Instance.RewardsSetSynchronizer;
        bool terminal = set.Room is CombatRoom;

        if (!terminal && sync.IsRewardsSetCompleted(set))
            return true;

        // AutoGold (RewardsFlow.cs:95-100)
        if (AutoGold)
        {
            Reward? gold = set.Rewards.FirstOrDefault(r => r is GoldReward && !r.SuccessfullySelected && !attempted.Contains(r));
            if (gold != null)
            {
                var btn = FindRewardButton(screen, gold);
                if (btn == null || !btn.IsNodeReady() || !btn.IsEnabled)
                    return true;
                attempted.Add(gold);
                Log.Info("[Modelib] Auto-claiming GoldReward via NRewardButton.");
                claimState.AutoClaimTask = ClaimAutoRewardAndVerifyAsync(btn, gold, "GoldReward");
                return true;
            }
        }

        // AutoRelics for unlinked no-downside relics (RewardsFlow.cs:102-107)
        if (AutoRelics)
        {
            Reward? relic = set.Rewards.FirstOrDefault(
                r => r is RelicReward rr
                     && rr.ParentRewardSet == null
                     && IsNoDownside(rr.Relic)
                     && !r.SuccessfullySelected
                     && !attempted.Contains(r));
            if (relic != null)
            {
                var btn = FindRewardButton(screen, relic);
                if (btn == null || !btn.IsNodeReady() || !btn.IsEnabled)
                    return true;
                attempted.Add(relic);
                string relicName = ((RelicReward)relic).Relic?.Id.Entry ?? "RelicReward";
                Log.Info($"[Modelib] Auto-claiming no-downside RelicReward ({relicName}) via NRewardButton.");
                claimState.AutoClaimTask = ClaimAutoRewardAndVerifyAsync(btn, relic, $"RelicReward({relicName})");
                return true;
            }
        }

        return false;
    }

    private static async Task ClaimAutoRewardAndVerifyAsync(NRewardButton btn, Reward reward, string desc)
    {
        await InvokeButtonGetRewardAsync(btn);
        if (!reward.SuccessfullySelected)
            throw new InvalidOperationException($"自动领取奖励未成功（按钮拒领，SuccessfullySelected=false）：{desc}");
    }

    /// <summary>
    /// Claims a manually selected reward via its NRewardButton while maintaining a stack of ActiveClaimEntry per RewardsSet.
    /// Corresponds to Sts2Headless/Engine/RewardsFlow.cs:119-122 & NRewardButton.GetReward.
    /// </summary>
    internal static Task ClaimManualRewardAsync(NRewardsScreen screen, PendingRewards pr, Reward choice)
    {
        Pending = null;
        pr.AttemptedSet.Add(choice);
        var btn = FindRewardButton(screen, choice)
                  ?? throw new InvalidOperationException($"在 NRewardsScreen 上找不到奖励按钮：{choice.GetType().Name}");
        if (!btn.IsNodeReady() || !btn.IsEnabled)
            throw new InvalidOperationException($"奖励按钮尚未可点击：{choice.GetType().Name} (ready={btn.IsNodeReady()}, enabled={btn.IsEnabled})");

        var entry = new ActiveClaimEntry(pr.Set, choice, pr.AttemptedSet);
        ActiveClaims.Add(entry);
        var claimState = GetOrCreateClaimTasks(pr.Set);

        async Task RunClaim()
        {
            try
            {
                await InvokeButtonGetRewardAsync(btn);
            }
            finally
            {
                ActiveClaims.Remove(entry);
            }
        }

        Task t = RunClaim();
        claimState.ManualClaimTask = t;
        return t;
    }

    /// <summary>
    /// Leaves NRewardsScreen via its own OnProceedButtonPressed lifecycle.
    /// Corresponds to NRewardsScreen.OnProceedButtonPressed & Sts2Headless/Engine/RewardsFlow.cs:113-117.
    /// </summary>
    internal static Task LeaveRewardsScreenAsync(NRewardsScreen screen, PendingRewards pr)
    {
        if (!IsProceedButtonEnabled(screen))
            throw new InvalidOperationException("NRewardsScreen 继续/跳过按钮当前不可点击（IsEnabled=false），拒绝离开。");

        Pending = null;
        MarkDismissed(pr.Set);
        RewardsScreenProceedMethod.Invoke(screen, new object?[] { null });
        return Task.CompletedTask;
    }

    private static Task InvokeButtonGetRewardAsync(NRewardButton button) =>
        (Task)RewardButtonGetRewardMethod.Invoke(button, null)!;

    private static NRewardButton? FindRewardButton(NRewardsScreen screen, Reward target)
    {
        var controls = (List<Godot.Control>)RewardsScreenButtonsField.GetValue(screen)!;
        foreach (var ctrl in controls)
        {
            if (ctrl is NRewardButton rb && ReferenceEquals(rb.Reward, target))
                return rb;
            if (ctrl is NLinkedRewardSet linked)
            {
                var container = (Godot.Control?)LinkedContainerField.GetValue(linked);
                if (container == null) continue;
                foreach (var child in container.GetChildren())
                {
                    if (child is NRewardButton lrb && ReferenceEquals(lrb.Reward, target))
                        return lrb;
                }
            }
        }
        return null;
    }
}
