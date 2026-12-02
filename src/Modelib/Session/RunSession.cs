using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Headless;

/// <summary>
/// Live-client session adapter implementing all 13 DecisionKind values (0..12) against the GUI client's
/// real rooms, overlays, synchronizers, and CardSelectorStack.
/// Every candidate generation & ordering rule cites the corresponding member in Sts2Headless/Engine/RunSession.cs (commit f77831b).
/// </summary>
public sealed class RunSession : IDisposable
{
    public static bool LoopCut = true;
    public static int StallTurns;

    private static readonly HashSet<string> ExcludedEventOptions = new(StringComparer.Ordinal)
    {
        "TRIAL.pages.REJECT.options.DOUBLE_DOWN",
    };

    private static readonly FieldInfo CardRewardOptionsField =
        AccessTools.Field(typeof(NCardRewardSelectionScreen), "_options")
        ?? throw new MissingFieldException(typeof(NCardRewardSelectionScreen).FullName, "_options");

    private static readonly FieldInfo CardRewardAltsField =
        AccessTools.Field(typeof(NCardRewardSelectionScreen), "_extraOptions")
        ?? throw new MissingFieldException(typeof(NCardRewardSelectionScreen).FullName, "_extraOptions");

    private static readonly FieldInfo CardRewardTcsField =
        AccessTools.Field(typeof(NCardRewardSelectionScreen), "_completionSource")
        ?? throw new MissingFieldException(typeof(NCardRewardSelectionScreen).FullName, "_completionSource");

    private static readonly FieldInfo CardRewardRowField =
        AccessTools.Field(typeof(NCardRewardSelectionScreen), "_cardRow")
        ?? throw new MissingFieldException(typeof(NCardRewardSelectionScreen).FullName, "_cardRow");

    private static readonly MethodInfo CardRewardSelectCardMethod =
        AccessTools.Method(typeof(NCardRewardSelectionScreen), "SelectCard")
        ?? throw new MissingMethodException(typeof(NCardRewardSelectionScreen).FullName, "SelectCard");

    private static readonly MethodInfo CardRewardSelectAltMethod =
        AccessTools.Method(typeof(NCardRewardSelectionScreen), "OnAlternateRewardSelected")
        ?? throw new MissingMethodException(typeof(NCardRewardSelectionScreen).FullName, "OnAlternateRewardSelected");

    private static readonly FieldInfo CardHolderClickableField =
        AccessTools.Field(typeof(NCardHolder), "_isClickable")
        ?? throw new MissingFieldException(typeof(NCardHolder).FullName, "_isClickable");

    private static readonly FieldInfo MapScreenPointsDictField =
        AccessTools.Field(typeof(NMapScreen), "_mapPointDictionary")
        ?? throw new MissingFieldException(typeof(NMapScreen).FullName, "_mapPointDictionary");

    private static readonly FieldInfo MapScreenMapField =
        AccessTools.Field(typeof(NMapScreen), "_map")
        ?? throw new MissingFieldException(typeof(NMapScreen).FullName, "_map");

    private static readonly FieldInfo BundleListField =
        AccessTools.Field(typeof(NChooseABundleSelectionScreen), "_bundles")
        ?? throw new MissingFieldException(typeof(NChooseABundleSelectionScreen).FullName, "_bundles");

    private static readonly FieldInfo BundleRowField =
        AccessTools.Field(typeof(NChooseABundleSelectionScreen), "_bundleRow")
        ?? throw new MissingFieldException(typeof(NChooseABundleSelectionScreen).FullName, "_bundleRow");

    private static readonly FieldInfo BundleSelectedNodeField =
        AccessTools.Field(typeof(NChooseABundleSelectionScreen), "_selectedBundle")
        ?? throw new MissingFieldException(typeof(NChooseABundleSelectionScreen).FullName, "_selectedBundle");

    private static readonly FieldInfo BundleTcsField =
        AccessTools.Field(typeof(NChooseABundleSelectionScreen), "_completionSource")
        ?? throw new MissingFieldException(typeof(NChooseABundleSelectionScreen).FullName, "_completionSource");

    private static readonly MethodInfo BundleClickedMethod =
        AccessTools.Method(typeof(NChooseABundleSelectionScreen), "OnBundleClicked")
        ?? throw new MissingMethodException(typeof(NChooseABundleSelectionScreen).FullName, "OnBundleClicked");

    private static readonly MethodInfo BundleConfirmMethod =
        AccessTools.Method(typeof(NChooseABundleSelectionScreen), "ConfirmSelection")
        ?? throw new MissingMethodException(typeof(NChooseABundleSelectionScreen).FullName, "ConfirmSelection");

    private static readonly FieldInfo TreasureRelicCollectionField =
        AccessTools.Field(typeof(NTreasureRoom), "_relicCollection")
        ?? throw new MissingFieldException(typeof(NTreasureRoom).FullName, "_relicCollection");

    private readonly UiFlows _uiFlows = new();
    private readonly IDisposable? _selectorScope;
    internal readonly AgentCardSelector Selector = new();
    private readonly List<(Task Task, string Label)> _inflight = new();
    private readonly Dictionary<string, (double foes, int energy, int stars, int block, int run, bool grew)> _loopSeen = new();
    private readonly List<int> _selected = new();
    private readonly HashSet<object> _failed = new(ReferenceEqualityComparer.Instance);

    private PendingCardChoice? _selecting;
    private AbstractRoom? _room;
    private AbstractRoom? _cancelRoom;
    private bool _roomLeft;
    private bool _restChosen;
    private bool _chestOpened;
    private bool _relicDecided;

    private ICombatState? _endedTurnCombat;
    private int _endedTurnNumber = -1;

    private object? _loopCombat;
    private int _loopTurn = -1;
    private int _loopStep = -1;
    private bool _loopLast;
    private bool _disposed;

    private RestSiteSynchronizer? _subscribedRestSync;
    private ActionExecutor? _subscribedActionExecutor;

    // Corresponds to Sts2Headless/Engine/RunSession.cs:164, 211 (CardSelectorStack.SetTestSelector + RestSiteSynchronizer)
    public RunSession() : this(readOnly: false) { }

    /// <summary>readOnly (advice frames, decision D27): leave the game's card-selection popups to the player.</summary>
    public RunSession(bool readOnly)
    {
        _selectorScope = readOnly ? null : CardSelectorStack.SetTestSelector(Selector);
    }

    public void AttachRunSynchronizers()
    {
        if (_subscribedRestSync == null && RunManager.Instance.RestSiteSynchronizer is { } rs)
        {
            rs.AfterPlayerOptionChosen += OnRestOptionChosen;
            _subscribedRestSync = rs;
        }
        if (_subscribedActionExecutor == null && RunManager.Instance.ActionExecutor is { } ae)
        {
            ae.AfterActionExecuted += OnAfterGameActionExecuted;
            _subscribedActionExecutor = ae;
        }
    }

    private static void OnAfterGameActionExecuted(GameAction action) =>
        Modelib.LiveHooks.RecordGameActionExceptionIfAny(action);

    // Corresponds to Sts2Headless/Engine/RunSession.cs:342 (RunSession.State)
    public static RunState State =>
        RunManager.Instance.DebugOnlyGetState()
        ?? throw new InvalidOperationException("当前不存在活动 RunState。");

    private static Player Me => State.Players[0];

    // Corresponds to Sts2Headless/Engine/RunSession.cs:846-858 (RunSession.RestHealInfo)
    internal static (int actual, int nominal, int extra) RestHealInfo(Player p)
    {
        var cr = p.Creature;
        int nominal = (int)HealRestSiteOption.GetHealAmount(p);
        int actual = Math.Clamp(nominal, 0, Math.Max(0, cr.MaxHp - cr.CurrentHp));
        int extra = 0;
        foreach (var m in p.RunState.IterateHookListeners(null))
        {
            int n = m.ModifyExtraRestSiteHealText(p, Array.Empty<LocString>()).Count;
            if (n > 0 && m.ModifyRestSiteHealAmount(cr, 100m) == 100m)
                extra += n;
        }
        return (actual, nominal, extra);
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:538-539 (RunSession.Selecting / SelectedIndices)
    internal PendingCardChoice? Selecting => _selecting;

    internal IReadOnlyList<int> SelectedIndices => _selected;

    // Corresponds to Sts2Headless/Engine/RunSession.cs:167 (whole-run mode only)
    public bool CombatOnly => false;

    // Corresponds to Sts2Headless/Engine/RunSession.cs:348 & GameShim.cs:59-60
    public bool IsVictory => State.IsGameOver && Modelib.LiveHooks.LastRunVictory == true;

    // Corresponds to Sts2Headless/Engine/RunSession.cs:52, 448
    public int Steps { get; private set; }

    internal bool RoomLeft => _roomLeft;
    internal bool ChestOpened { get => _chestOpened; set => _chestOpened = value; }
    internal bool RelicDecided { get => _relicDecided; set => _relicDecided = value; }
    internal ICombatState? EndedTurnCombat => _endedTurnCombat;
    internal int EndedTurnNumber => _endedTurnNumber;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_subscribedRestSync != null)
        {
            _subscribedRestSync.AfterPlayerOptionChosen -= OnRestOptionChosen;
            _subscribedRestSync = null;
        }
        if (_subscribedActionExecutor != null)
        {
            _subscribedActionExecutor.AfterActionExecuted -= OnAfterGameActionExecuted;
            _subscribedActionExecutor = null;
        }
        _selectorScope?.Dispose();
        Selector.Pending?.Cancel();
        _inflight.Clear();
        _uiFlows.Dispose();
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:336-340 (RunSession.OnRestOptionChosen)
    private void OnRestOptionChosen(RestSiteOption option, bool success, ulong _)
    {
        if (success)
            _restChosen = true;
        else
            _failed.Add(option);
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:427-432 (room transition reset)
    public void SyncRoomChange(AbstractRoom? currentRoom)
    {
        if (!ReferenceEquals(currentRoom, _room))
        {
            _room = currentRoom;
            _roomLeft = false;
            _restChosen = false;
            _chestOpened = false;
            _relicDecided = false;
            _endedTurnCombat = null;
            _endedTurnNumber = -1;
            _failed.Clear();
        }
    }

    internal bool HasPendingInflight => _inflight.Any(x => !x.Task.IsCompleted);

    // Corresponds to Sts2Headless/Engine/RunSession.cs:502-509 (RunSession.Fault)
    public string? CheckFault()
    {
        for (int i = _inflight.Count - 1; i >= 0; i--)
        {
            var (t, label) = _inflight[i];
            if (t.IsCompletedSuccessfully)
            {
                _inflight.RemoveAt(i);
            }
            else if (t.IsFaulted)
            {
                _inflight.RemoveAt(i);
                return $"执行“{label}”出错：{t.Exception!.GetBaseException().Message}";
            }
            else if (t.IsCanceled)
            {
                _inflight.RemoveAt(i);
                return $"执行“{label}”被意外取消。";
            }
        }
        return null;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:446-454 (RunSession.Choose)
    public void Choose(Decision d, int index)
    {
        if (index < 0 || index >= d.Choices.Count)
            throw new ArgumentOutOfRangeException(nameof(index), $"共 {d.Choices.Count} 个候选，收到 {index}");

        // Clear outer PendingRewards as soon as an action is chosen on Rewards screen (RewardsFlow.cs:111-112)
        if (d.Kind == DecisionKind.Rewards)
            RewardsFlow.Pending = null;

        Steps++;
        var choice = d.Choices[index];
        Log.Info($"[Modelib] Executing step={Steps} decision={d.Kind} actionIndex={index} kind={choice.Kind} label=\"{choice.Label}\"");

        Task t = choice.Run();
        if (t.IsFaulted)
            throw new InvalidOperationException($"执行“{choice.Label}”出错：{t.Exception!.GetBaseException().Message}", t.Exception);
        if (t.IsCanceled)
            throw new InvalidOperationException($"执行“{choice.Label}”被意外取消。");
        if (!t.IsCompleted)
            _inflight.Add((t, choice.Label));
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:418 (DecisionKind.GameOver)
    public Decision BuildGameOverDecision()
    {
        if (!Modelib.LiveHooks.LastRunVictory.HasValue)
            throw new InvalidOperationException("终局界面尚未收到 RunManager.OnEnded 的明确胜负结果。");
        return new Decision(DecisionKind.GameOver) { Context = Modelib.LiveHooks.LastRunVictory.Value ? "胜利" : "失败" };
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:543-556 (auto-resolve trivial CardSelect before taking a frame)
    public bool TryAutoResolveCardSelect(PendingCardChoice pc)
    {
        if (!ReferenceEquals(pc, _selecting))
        {
            _selecting = pc;
            _selected.Clear();
        }

        int max = Math.Min(pc.Max, pc.Options.Count);
        int min = Math.Min(pc.Min, max);
        bool upgrade = pc.Info?.Method == "FromDeckForUpgrade" && max > 0;
        if (upgrade)
            min = Math.Max(min, 1);
        bool cancel = pc.Cancelable && !upgrade && _selected.Count == 0 && !ReferenceEquals(_cancelRoom, State.CurrentRoom);

        if (max == 0 || (min == max && max == pc.Options.Count && !cancel))
        {
            Log.Info($"[Modelib] Auto-resolving forced CardSelect (min={min}, max={max}, options={pc.Options.Count}).");
            pc.Resolve(Enumerable.Range(0, max).ToList());
            return true;
        }

        return false;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:541-574 (RunSession.CardSelectDecision)
    public Decision BuildCardSelectDecision(PendingCardChoice pc)
    {
        if (!ReferenceEquals(pc, _selecting))
        {
            _selecting = pc;
            _selected.Clear();
        }
        return BuildCardSelectDecisionCore(pc, readOnly: false);
    }

    internal Decision BuildReadOnlyCardSelectDecision(PendingCardChoice pc, IReadOnlyList<int> selectedIndices)
    {
        _selecting = pc;
        _selected.Clear();
        _selected.AddRange(selectedIndices);
        return BuildCardSelectDecisionCore(pc, readOnly: true);
    }

    internal void ClearReadOnlyCardSelect()
    {
        _selecting = null;
        _selected.Clear();
    }

    private static Task RejectReadOnlyChoice() =>
        throw new InvalidOperationException("只读建议决策不可执行。");

    private Decision BuildCardSelectDecisionCore(PendingCardChoice pc, bool readOnly)
    {
        int max = Math.Min(pc.Max, pc.Options.Count);
        int min = Math.Min(pc.Min, max);
        bool upgrade = pc.Info?.Method == "FromDeckForUpgrade" && max > 0;
        if (upgrade)
            min = Math.Max(min, 1);
        bool cancel = pc.Cancelable && !upgrade && _selected.Count == 0 && !ReferenceEquals(_cancelRoom, State.CurrentRoom);

        var d = new Decision(DecisionKind.CardSelect)
        {
            Context = $"选 {min}..{max} 张，已选 {_selected.Count}",
            Selected = _selected.Count,
        };

        bool upgradeAny = pc.Info?.Method is { } meth && meth.Contains("ForUpgrade", StringComparison.Ordinal);
        for (int i = 0; i < pc.Options.Count; i++)
        {
            if (_selected.Contains(i))
                continue;
            int k = i;
            d.Add(ActionKind.SelectCard, "选 " + pc.Options[i].Id.Entry, readOnly ? RejectReadOnlyChoice : () =>
            {
                _selected.Add(k);
                if (_selected.Count >= max)
                    pc.Resolve(_selected.ToList());
                return Task.CompletedTask;
            }, a: pc.Options[i], b: upgradeAny ? Observation.UpgradedCopy(pc.Options[i]) : null);
        }

        if (_selected.Count >= min)
        {
            d.Add(ActionKind.ConfirmSelection, "确认", readOnly ? RejectReadOnlyChoice : () =>
            {
                pc.Resolve(_selected.ToList());
                return Task.CompletedTask;
            });
        }

        if (cancel)
        {
            d.Add(ActionKind.Leave, "取消", readOnly ? RejectReadOnlyChoice : () =>
            {
                _cancelRoom = State.CurrentRoom;
                pc.Resolve(Array.Empty<int>());
                return Task.CompletedTask;
            });
        }

        return d;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:577-600 (RunSession.ShowRewardCards & CardRewardDecision)
    internal static void ShowRewardCards(Decision d, RewardsSet set, CardReward cr)
    {
        var z = Observation.RewardZone(set, cr);
        foreach (var c in cr.Cards)
            d.Shown.Add((c, z, 0));
    }

    internal static (IReadOnlyList<CardCreationResult> Cards, IReadOnlyList<CardRewardAlternative> Alts, TaskCompletionSource<int?>? Tcs) InspectCardRewardScreen(NCardRewardSelectionScreen screen)
    {
        var cards = (IReadOnlyList<CardCreationResult>?)CardRewardOptionsField.GetValue(screen) ?? Array.Empty<CardCreationResult>();
        var alts = (IReadOnlyList<CardRewardAlternative>?)CardRewardAltsField.GetValue(screen) ?? Array.Empty<CardRewardAlternative>();
        var tcs = (TaskCompletionSource<int?>?)CardRewardTcsField.GetValue(screen);
        return (cards, alts, tcs);
    }

    internal static bool AreCardRewardHoldersReady(NCardRewardSelectionScreen screen)
    {
        var (cards, _, tcs) = InspectCardRewardScreen(screen);
        if (tcs == null || tcs.Task.IsCompleted)
            return false;
        if (CardRewardRowField.GetValue(screen) is not Godot.Control row || !row.IsNodeReady())
            return false;
        var holders = row.GetChildren().OfType<NGridCardHolder>().ToList();
        if (holders.Count != cards.Count)
            return false;
        foreach (var h in holders)
        {
            if (!h.IsNodeReady())
                return false;
            if (CardHolderClickableField.GetValue(h) is false)
                return false;
        }
        return true;
    }

    public Decision BuildCardRewardDecision(NCardRewardSelectionScreen screen)
    {
        var (cards, alts, tcs) = InspectCardRewardScreen(screen);
        if (tcs == null || tcs.Task.IsCompleted)
            throw new InvalidOperationException("NCardRewardSelectionScreen 尚未进入等待选择状态。");

        var d = new Decision(DecisionKind.CardReward);
        if (RewardsFlow.ActiveSet is { } set)
        {
            foreach (var r in RewardsFlow.Unclaimed(set, RewardsFlow.ActiveAttempted, RewardsFlow.ActiveChoice))
            {
                d.Shown.Add((r, Zone.Offer, 0));
                if (r is CardReward other)
                    ShowRewardCards(d, set, other);
            }
        }

        for (int i = 0; i < cards.Count; i++)
        {
            int k = i;
            CardModel targetCard = cards[i].Card;
            d.Add(ActionKind.PickCardReward, "拿 " + targetCard.Id.Entry, () =>
            {
                NCardHolder holder = screen.GetCardHolder(targetCard);
                if (CardHolderClickableField.GetValue(holder) is false)
                    throw new InvalidOperationException($"卡牌奖励按钮 {targetCard.Id.Entry} 当前不可点击（_isClickable=false）。");
                CardRewardSelectCardMethod.Invoke(screen, new object?[] { holder });
                if (!tcs.Task.IsCompletedSuccessfully || tcs.Task.Result != k)
                    throw new InvalidOperationException($"点击卡牌奖励 {targetCard.Id.Entry} 未被界面接受（completed={tcs.Task.IsCompletedSuccessfully}, result={tcs.Task.Status}）。");
                return Task.CompletedTask;
            }, a: targetCard);
        }

        for (int i = 0; i < alts.Count; i++)
        {
            int altIdx = i;
            int expectedResult = cards.Count + i;
            string optId = alts[i].OptionId;
            d.Add(ActionKind.CardRewardAlt, optId, () =>
            {
                CardRewardSelectAltMethod.Invoke(screen, new object?[] { altIdx });
                if (!tcs.Task.IsCompletedSuccessfully || tcs.Task.Result != expectedResult)
                    throw new InvalidOperationException($"点击卡牌奖励替代项 {optId} 未被界面接受。");
                return Task.CompletedTask;
            }, key: Vocab.Alt(optId));
        }

        return d;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:602-613 (RunSession.BundleDecision) & NChooseABundleSelectionScreen
    internal static (IReadOnlyList<IReadOnlyList<CardModel>> Bundles, TaskCompletionSource<IEnumerable<IReadOnlyList<CardModel>>>? Tcs) InspectBundleScreen(NChooseABundleSelectionScreen screen)
    {
        var bundles = (IReadOnlyList<IReadOnlyList<CardModel>>?)BundleListField.GetValue(screen) ?? Array.Empty<IReadOnlyList<CardModel>>();
        var tcs = (TaskCompletionSource<IEnumerable<IReadOnlyList<CardModel>>>?)BundleTcsField.GetValue(screen);
        return (bundles, tcs);
    }

    public Decision BuildBundleDecision(NChooseABundleSelectionScreen screen)
    {
        var (bundles, tcs) = InspectBundleScreen(screen);
        if (tcs == null || tcs.Task.IsCompleted)
            return new Decision(DecisionKind.Stuck) { Context = "NChooseABundleSelectionScreen 尚未就绪" };

        var d = new Decision(DecisionKind.Bundle);
        for (int i = 0; i < bundles.Count; i++)
        {
            int k = i;
            foreach (var c in bundles[i])
                d.Shown.Add((c, i == 0 ? Zone.Pack1 : Zone.Pack2, 0));

            d.Add(ActionKind.PickBundle, "卡包 " + string.Join("+", bundles[i].Select(c => c.Id.Entry)), () =>
            {
                var row = (Godot.Control)BundleRowField.GetValue(screen)!;
                var bundleNode = row.GetChild<NCardBundle>(k);
                if (BundleSelectedNodeField.GetValue(screen) == null)
                    BundleClickedMethod.Invoke(screen, new object?[] { bundleNode });
                BundleConfirmMethod.Invoke(screen, new object?[] { null });
                return Task.CompletedTask;
            }, a: bundles[i].FirstOrDefault(), f0: i);
        }

        return d;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:644-671 (RunSession.RewardsDecision)
    public Decision BuildRewardsDecision(NRewardsScreen screen, PendingRewards pr)
    {
        var d = new Decision(DecisionKind.Rewards) { Context = pr.IsTerminal ? "战斗奖励" : "额外奖励" };
        var available = pr.Available;
        foreach (var r in available)
        {
            var reward = r;
            d.Add(ActionKind.TakeReward, "领 " + RewardLabel(reward), () =>
            {
                _ = RewardsFlow.ClaimManualRewardAsync(screen, pr, reward);
                return Task.CompletedTask;
            }, a: reward);
        }

        foreach (var r in available)
        {
            if (r is CardReward cr)
                ShowRewardCards(d, pr.Set, cr);
        }

        if (!pr.Set.DisallowSkipping || available.Count == 0)
        {
            d.Add(ActionKind.Leave, "离开", () => RewardsFlow.LeaveRewardsScreenAsync(screen, pr));
        }

        AddPotionActions(d);

        if (!Me.HasOpenPotionSlots && pr.Set.Rewards.Any(r => r is PotionReward && !r.SuccessfullySelected))
        {
            AddPotionDiscards(d);
            foreach (var r in pr.Set.Rewards)
            {
                if (r is PotionReward { Potion: not null } p && !p.SuccessfullySelected)
                    d.Shown.Add((p, Zone.Offer, 0));
            }
        }

        return d;
    }

    private static string RewardLabel(Reward r) => r switch
    {
        GoldReward => "金币",
        PotionReward p => "药水 " + p.Potion?.Id.Entry,
        RelicReward rr => "遗物 " + rr.Relic?.Id.Entry,
        CardReward => "卡牌奖励",
        _ => r.GetType().Name,
    };

    // Corresponds to Sts2Headless/Engine/RunSession.cs:616-629 (RunSession.CrystalSphereDecision)
    public Decision BuildCrystalSphereDecision(CrystalSphereMinigame m)
    {
        var d = new Decision(DecisionKind.Minigame) { Context = $"Crystal Sphere 剩余 {m.DivinationCount} 次" };
        int w = m.GridSize.X, h = m.GridSize.Y;
        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < h; y++)
            {
                var cell = m.cells[x, y];
                if (!cell.IsHidden)
                    continue;
                int cx = x, cy = y;
                d.Add(ActionKind.MinigameCell, $"小 ({cx},{cy})", () =>
                {
                    m.SetTool(CrystalSphereMinigame.CrystalSphereToolType.Small);
                    return m.CellClicked(cell);
                }, f0: cx, f1: cy, f2: 0);
                d.Add(ActionKind.MinigameCell, $"大 ({cx},{cy})", () =>
                {
                    m.SetTool(CrystalSphereMinigame.CrystalSphereToolType.Big);
                    return m.CellClicked(cell);
                }, f0: cx, f1: cy, f2: 1);
            }
        }
        return d;
    }

    internal static bool IsEventOptionButtonClickable(NEventOptionButton? b) =>
        b != null
        && Godot.GodotObject.IsInstanceValid(b)
        && b.IsNodeReady()
        && b.IsEnabled
        && b.MouseFilter == Godot.Control.MouseFilterEnum.Stop
        && b.Option is { IsLocked: false };

    // Corresponds to Sts2Headless/Engine/RunSession.cs:761-782 (RunSession.EventDecision) & NEventRoom.OptionButtonClicked:302-318
    public Decision BuildEventDecision(EventModel ev)
    {
        if (Modelib.LiveHooks.PendingEventOptionTask is { IsFaulted: true } faulted)
            throw new InvalidOperationException($"事件 {ev.Id.Entry} 选项执行出错：{faulted.Exception!.GetBaseException().Message}");
        if (Modelib.LiveHooks.PendingEventOptionTask is { IsCanceled: true })
            throw new InvalidOperationException($"事件 {ev.Id.Entry} 选项执行被意外取消。");
        if (Modelib.LiveHooks.PendingEventOptionTask is { IsCompleted: false })
            throw new InvalidOperationException($"事件 {ev.Id.Entry} 选项仍在执行。");

        var evRoom = NEventRoom.Instance
                     ?? throw new InvalidOperationException($"事件 {ev.Id.Entry} 缺少 NEventRoom 实例。");
        var clickableButtons = evRoom.Layout?.OptionButtons
            .Where(IsEventOptionButtonClickable)
            .ToList() ?? new List<NEventOptionButton>();

        var d = new Decision(DecisionKind.Event) { Context = ev.Id.Entry };
        var opts = ev.CurrentOptions;
        for (int i = 0; i < opts.Count; i++)
        {
            var opt = opts[i];
            if (opt.IsLocked || ExcludedEventOptions.Contains(opt.TextKey))
                continue;
            var btn = clickableButtons.FirstOrDefault(b => ReferenceEquals(b.Option, opt));
            if (btn == null)
                throw new InvalidOperationException($"事件 {ev.Id.Entry} 选项 {opt.TextKey} 在当前 NEventRoom 页面上找不到已启用可点击的按钮。");

            int k = i;
            object? tip = HoverObject(opt);
            // Re-verify button is enabled/clickable right before clicking via NEventRoom.OptionButtonClicked(opt, k).
            d.Add(ActionKind.EventOption, opt.TextKey, () =>
            {
                var activeRoom = NEventRoom.Instance
                                 ?? throw new InvalidOperationException($"点击事件选项 {opt.TextKey} 时 NEventRoom 已不存在。");
                var liveBtn = activeRoom.Layout?.OptionButtons.FirstOrDefault(b => ReferenceEquals(b?.Option, opt));
                if (!IsEventOptionButtonClickable(liveBtn))
                    throw new InvalidOperationException($"事件选项按钮 {opt.TextKey} 当前未启用或不可点击（enabled={liveBtn?.IsEnabled}, mouseFilter={liveBtn?.MouseFilter}, locked={opt.IsLocked}）。");
                activeRoom.OptionButtonClicked(opt, k);
                return Task.CompletedTask;
            }, a: opt, b: tip);
        }

        if (d.Choices.Count == 0)
            return new Decision(DecisionKind.Stuck) { Context = $"事件 {ev.Id.Entry} 没有可选项" };

        AddPotionActions(d);
        return d;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:864-883 (RunSession.RestDecision)
    public Decision? TryBuildRestDecision()
    {
        if (_roomLeft)
            return null;

        var sync = RunManager.Instance.RestSiteSynchronizer;
        var opts = sync.GetLocalOptions();
        var d = new Decision(DecisionKind.RestSite);
        bool canSmith = opts.Any(o => o is SmithRestSiteOption && o.IsEnabled && !_failed.Contains(o));
        for (int i = 0; i < opts.Count; i++)
        {
            var opt = opts[i];
            if (!opt.IsEnabled || _failed.Contains(opt))
                continue;
            if (opt is HealRestSiteOption && canSmith && RestHealInfo(Me) is { actual: 0, extra: 0 })
                continue;
            int k = i;
            d.Add(ActionKind.RestOption, opt.OptionId, async () =>
            {
                NRestSiteRoom.Instance?.DisableOptions();
                bool ok = await sync.ChooseLocalOption(k);
                if (ok)
                    NRestSiteRoom.Instance?.AfterSelectingOption(opt);
            }, a: opt);
        }

        if (d.Choices.Count == 0)
            return null;
        if (_restChosen)
            d.Add(ActionKind.Leave, "离开", () =>
            {
                _roomLeft = true;
                return Task.CompletedTask;
            });
        if (_restChosen && d.Choices.Count == 1)
            return null;

        AddPotionActions(d);
        return d;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:885-955 (RunSession.ShopDecision & FakeMerchantDecision)
    // Pure read during encoding (never mutates cre.SetUsed); BOTH MerchantRoom and FakeMerchant (which registers
    // its inventory in FakeMerchant.BeforeEventStarted:125) go through MerchantSynchronizer.PurchaseLocalEntry:84-109.
    public Decision BuildShopDecision(MerchantRoom _)
    {
        var inv = RunManager.Instance.MerchantSynchronizer.GetLocalInventory();
        var d = new Decision(DecisionKind.Shop) { Context = $"金币 {Me.Gold}" };
        AddShopEntries(d, inv);
        d.Add(ActionKind.Leave, "离开", () =>
        {
            _roomLeft = true;
            return Task.CompletedTask;
        });
        AddPotionActions(d);
        if (!Me.HasOpenPotionSlots && inv.AllEntries.Any(e => e is MerchantPotionEntry && e.IsStocked && e.EnoughGold && !_failed.Contains(e)))
            AddPotionDiscards(d);
        if (!Me.HasOpenPotionSlots)
        {
            foreach (var e in inv.AllEntries)
            {
                if (e is MerchantPotionEntry { Model: { } p } && e.IsStocked)
                    d.Shown.Add((p, Zone.Offer, e.Cost));
            }
        }
        return d;
    }

    public Decision BuildFakeMerchantDecision(FakeMerchant fm)
    {
        var d = new Decision(DecisionKind.Shop) { Context = $"假商人 金币 {Me.Gold}" };
        AddShopEntries(d, fm.Inventory);
        d.Add(ActionKind.Leave, "离开", () =>
        {
            _roomLeft = true;
            return Task.CompletedTask;
        });
        AddPotionActions(d);
        return d;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:917-955 & MerchantSynchronizer.PurchaseLocalEntry:84-109 (NMerchantSlot.OnSelected:402)
    private void AddShopEntries(Decision d, MerchantInventory inv)
    {
        bool allowCardRemoval = Hook.ShouldAllowMerchantCardRemoval(Me.RunState, Me);
        foreach (MerchantEntry e in inv.AllEntries)
        {
            bool removalBlocked = e is MerchantCardRemovalEntry remCheck && (remCheck.Used || !allowCardRemoval);
            if (e.IsStocked && !e.EnoughGold && !_failed.Contains(e) && !removalBlocked)
                d.Locked.Add((EntryObject(e), e.Cost));
            if (!e.IsStocked || !e.EnoughGold || _failed.Contains(e) || removalBlocked)
                continue;
            if (e is MerchantPotionEntry && !Me.HasOpenPotionSlots)
                continue;
            if (e is MerchantCardRemovalEntry removal)
            {
                d.Add(ActionKind.Buy, $"买 删牌 ({e.Cost})", async () =>
                {
                    if (await RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(removal))
                        _failed.Clear();
                    else
                        _failed.Add(removal);
                }, a: removal, f0: e.Cost);
                continue;
            }

            var entry = e;
            d.Add(ActionKind.Buy, $"买 {EntryLabel(entry)} ({entry.Cost})", async () =>
            {
                if (await RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(entry))
                    _failed.Clear();
                else
                    _failed.Add(entry);
            }, a: EntryObject(entry), f0: entry.Cost);
        }
    }

    private static object EntryObject(MerchantEntry e) => e switch
    {
        MerchantCardEntry { CreationResult.Card: { } card } => card,
        MerchantRelicEntry { Model: { } r } => r,
        MerchantPotionEntry { Model: { } p } => p,
        _ => e,
    };

    private static string EntryLabel(MerchantEntry e) => e switch
    {
        MerchantCardEntry c => c.CreationResult?.Card.Id.Entry ?? "卡牌",
        MerchantRelicEntry r => r.Model?.Id.Entry ?? "遗物",
        MerchantPotionEntry p => p.Model?.Id.Entry ?? "药水",
        MerchantCardRemovalEntry => "删牌",
        _ => e.GetType().Name,
    };

    // Corresponds to Sts2Headless/Engine/RunSession.cs:989-998 (RunSession.TreasureDecision) & NTreasureRoomRelicCollection
    public Decision BuildTreasureDecision(NTreasureRoom roomNode)
    {
        var sync = RunManager.Instance.TreasureRoomRelicSynchronizer;
        var relics = sync.CurrentRelics;
        if (relics == null || relics.Count == 0)
            return new Decision(DecisionKind.Stuck) { Context = "TreasureRoom 没有可选择的遗物" };

        var collection = (NTreasureRoomRelicCollection)TreasureRelicCollectionField.GetValue(roomNode)!;
        var d = new Decision(DecisionKind.Treasure);
        for (int i = 0; i < relics.Count; i++)
        {
            int k = i;
            d.Add(ActionKind.PickRelic, "拿 " + relics[i].Id.Entry, async () =>
            {
                _relicDecided = true;
                sync.PickRelicLocally(k);
                await collection.RelicPickingFinished();
                if (Modelib.LiveHooks.LastRelicObtainTask is { IsCompleted: false } obtainTask)
                    await obtainTask;
            }, a: relics[i]);
        }

        // Skip as the game's own button does (NTreasureRoom.OnProceedButtonReleased): SkipRelicLocally, then leave the room.
        // RelicPickingFinished never completes on this path, so it is not awaited; the probe's treasure branch then calls
        // ProceedFromTerminalRewardsScreen once (_relicDecided).
        d.Add(ActionKind.SkipRelic, "跳过", () =>
        {
            _relicDecided = true;
            sync.SkipRelicLocally();
        });

        AddPotionActions(d);
        return d;
    }

    internal async Task AutoClaimSingleTreasureRelicAsync(NTreasureRoom roomNode)
    {
        _relicDecided = true;
        var sync = RunManager.Instance.TreasureRoomRelicSynchronizer;
        var collection = (NTreasureRoomRelicCollection)TreasureRelicCollectionField.GetValue(roomNode)!;
        sync.PickRelicLocally(0);
        await collection.RelicPickingFinished();
        if (Modelib.LiveHooks.LastRelicObtainTask is { IsCompleted: false } obtainTask)
            await obtainTask;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:1002-1020 (RunSession.MapDecision) & NMapScreen.OnMapPointSelectedLocally:968-975
    public Decision BuildMapDecision()
    {
        var s = State;
        var cur = s.CurrentMapPoint;
        var next = RunSessionMap.Travelable(s);
        var d = new Decision(DecisionKind.Map)
        {
            Context = $"第 {s.CurrentActIndex + 1} 幕 {(cur == null ? "起点" : $"({cur.coord.col},{cur.coord.row})")}",
        };

        // Ordered ascending by column index matching RunSession.cs:1008 (next.OrderBy(p => p.coord.col))
        foreach (var p in next.OrderBy(p => p.coord.col))
        {
            var dest = p;
            d.Add(ActionKind.MapMove, $"→ ({p.coord.col},{p.coord.row}) {p.PointType}", () =>
            {
                var curState = State;
                var mapScreen = NMapScreen.Instance;
                if (mapScreen is not { IsOpen: true, IsTravelEnabled: true, IsTraveling: false })
                    throw new InvalidOperationException($"地图当前不允许旅行（open={mapScreen?.IsOpen}, travelEnabled={mapScreen?.IsTravelEnabled}, traveling={mapScreen?.IsTraveling}）。");
                if (!ActiveScreenContext.Instance.IsCurrent(mapScreen))
                    throw new InvalidOperationException("提交地图移动时 NMapScreen 已不是当前顶层界面。");
                if (!ReferenceEquals(MapScreenMapField.GetValue(mapScreen), curState.Map))
                    throw new InvalidOperationException("提交地图移动时 NMapScreen 地图不属于当前幕。");
                var dict = (Dictionary<MapCoord, NMapPoint>)MapScreenPointsDictField.GetValue(mapScreen)!;
                if (!dict.TryGetValue(dest.coord, out var node) || !node.IsNodeReady() || !node.IsEnabled)
                    throw new InvalidOperationException($"地图目标节点 ({dest.coord.col},{dest.coord.row}) 在当前 NMapScreen 上不可达。");
                mapScreen.OnMapPointSelectedLocally(node);
                return Task.CompletedTask;
            }, a: p);
        }

        if (d.Choices.Count == 0)
            return new Decision(DecisionKind.Stuck) { Context = $"地图上没有可去的节点（房间 {s.CurrentRoom?.GetType().Name}）" };

        AddPotionActions(d);
        return d;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:673-718 (RunSession.CombatDecision)
    public Decision BuildCombatDecision()
    {
        var pcs = Me.PlayerCombatState;
        if (pcs == null || pcs.Phase != PlayerTurnPhase.Play)
            return new Decision(DecisionKind.Stuck) { Context = $"战斗中但不在出牌阶段（{pcs?.Phase}）" };

        var cs = Me.Creature.CombatState!;
        var d = new Decision(DecisionKind.Combat) { Context = $"第 {pcs.TurnNumber} 回合" };

        // Targets order: [null] followed by alive cs.Creatures in combat order (RunSession.cs:691-692)
        var targets = new List<Creature?> { null };
        targets.AddRange(cs.Creatures.Where(c => c.IsAlive));

        // 1. Playable hand cards in hand order, inner loop over targets (RunSession.cs:693-702)
        foreach (CardModel c in PileType.Hand.GetPile(Me).Cards)
        {
            if (!c.CanPlay(out _, out _))
                continue;
            foreach (var t in targets)
            {
                if (c.CanPlayTargeting(t))
                {
                    var card = c;
                    var target = t;
                    d.Add(ActionKind.PlayCard, $"出 {card.Id.Entry}{TargetLabel(target)}", () =>
                    {
                        if (!card.TryManualPlay(target))
                            throw new InvalidOperationException($"出牌失败：卡牌 {card.Id.Entry} TryManualPlay 返回 false。");
                        return Task.CompletedTask;
                    }, a: card, b: target);
                }
            }
        }

        // 2. Usable potions in slot order, inner loop over targets (RunSession.cs:703-709)
        foreach (var p in UsablePotions(inCombat: true))
        {
            foreach (var t in targets)
            {
                if (p.IsValidTarget(t))
                {
                    var potion = p;
                    var target = t;
                    d.Add(ActionKind.UsePotion, $"用 {potion.Id.Entry}{TargetLabel(target)}", () =>
                    {
                        potion.EnqueueManualUse(target);
                        return Task.CompletedTask;
                    }, a: potion, b: target);
                }
            }
        }

        // 3. End turn (RunSession.cs:710-711)
        int turn = pcs.TurnNumber;
        d.Add(ActionKind.EndTurn, "结束回合", () =>
        {
            _endedTurnCombat = cs;
            _endedTurnNumber = turn;
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(Me, turn));
            return Task.CompletedTask;
        });

        // 4. LoopCut repeated-state truncation (RunSession.cs:74-105, 712-716)
        if (LoopCut && LoopRepeated(pcs, cs))
        {
            var end = d.Choices[^1];
            d.Choices.Clear();
            d.Choices.Add(end);
        }

        return d;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:74-111 (RunSession.LoopRepeated & WorstLossIfEndTurn)
    private bool LoopRepeated(PlayerCombatState pcs, ICombatState cs)
    {
        if (!ReferenceEquals(cs, _loopCombat) || pcs.TurnNumber != _loopTurn)
        {
            _loopSeen.Clear();
            _loopCombat = cs;
            _loopTurn = pcs.TurnNumber;
            _loopStep = -1;
        }
        if (Steps == _loopStep)
            return _loopLast;
        _loopStep = Steps;

        var foes = cs.Creatures.Where(c => !c.IsPlayer && c.Side != Me.Creature.Side && c.IsAlive).ToList();
        double total = foes.Sum(c => (double)c.CurrentHp + c.Block);
        string sig = string.Join(",", pcs.Hand.Cards.Select(c => $"{c.Id.Entry}+{c.CurrentUpgradeLevel}").OrderBy(x => x, StringComparer.Ordinal))
                     + $"|{Me.Creature.CurrentHp}|{foes.Count}"
                     + "|" + string.Join(",", Me.PotionSlots.Select(x => x?.Id.Entry ?? "-"));

        int run = 1;
        int energy = pcs.Energy;
        int stars = pcs.Stars;
        int block = Me.Creature.Block;
        bool grew = false;

        if (_loopSeen.TryGetValue(sig, out var prev)
            && Math.Abs(total - prev.foes) < Math.Max(1.0, 0.01 * prev.foes)
            && energy >= prev.energy
            && stars >= prev.stars
            && block >= prev.block)
        {
            run = prev.run + 1;
            grew = prev.grew || block > prev.block;
        }

        _loopSeen[sig] = (total, energy, stars, block, run, grew);
        _loopLast = run >= 4 && (!grew || WorstLossIfEndTurn(cs) <= 0);
        return _loopLast;
    }

    private static float WorstLossIfEndTurn(ICombatState cs)
    {
        Observation.EndTurnPreview(cs, Me, out float worst, out _, out _, out _, out _);
        return worst;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:632-640 (RunSession.HoverObject)
    private static object? HoverObject(EventOption opt)
    {
        if (opt.HoverTips == null)
            return null;
        foreach (var t in opt.HoverTips)
        {
            object? m = t is CardHoverTip ct ? ct.Card
                : t is HoverTip ht ? ht.CanonicalModel
                : null;
            if (m is CardModel or PotionModel || (m is RelicModel r && r.Id != opt.Relic?.Id))
                return m;
        }
        return null;
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:723-727 (RunSession.UsablePotions)
    private static IEnumerable<PotionModel> UsablePotions(bool inCombat) =>
        Me.CanUseOrRemovePotions && !Me.Creature.IsDead
            ? Me.Potions.Where(p => !p.IsQueued && p.PassesCustomUsabilityCheck
                                    && (p.Usage == PotionUsage.AnyTime || (inCombat && p.Usage == PotionUsage.CombatOnly)))
            : Enumerable.Empty<PotionModel>();

    // Corresponds to Sts2Headless/Engine/RunSession.cs:729-740 (RunSession.AddPotionDiscards)
    private static void AddPotionDiscards(Decision d)
    {
        if (!Me.CanUseOrRemovePotions)
            return;
        var slots = Me.PotionSlots;
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i] is { IsQueued: false } p)
            {
                uint slot = (uint)i;
                var potion = p;
                d.Add(ActionKind.DiscardPotion, "丢弃 " + potion.Id.Entry, () =>
                {
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(
                        new DiscardPotionGameAction(Me, slot, CombatManager.Instance.IsInProgress));
                    return Task.CompletedTask;
                }, a: potion);
            }
        }
    }

    // Corresponds to Sts2Headless/Engine/RunSession.cs:748-753 (RunSession.AddPotionActions)
    private static void AddPotionActions(Decision d)
    {
        foreach (var p in UsablePotions(inCombat: false))
        {
            if (p.IsValidTarget(Me.Creature) || p.IsValidTarget(null))
            {
                var potion = p;
                d.Add(ActionKind.UsePotion, "用 " + potion.Id.Entry, () =>
                {
                    potion.EnqueueManualUse(null);
                    return Task.CompletedTask;
                }, a: potion);
            }
        }
    }

    private static string TargetLabel(Creature? t) =>
        t == null ? "" : t.IsPlayer ? " → 自己" : $" → {t.Monster?.Id.Entry}";
}

public static class RunSessionMap
{
    // Corresponds to Sts2Headless/Engine/RunSession.cs:1026-1035 (RunSessionMap.Travelable)
    public static IEnumerable<MapPoint> Travelable(RunState s)
    {
        var map = s.Map;
        if (s.VisitedMapCoords.Count == 0)
            return new[] { map.StartingMapPoint };
        MapCoord last = s.VisitedMapCoords[^1];
        if (map.SecondBossMapPoint != null && last == map.BossMapPoint.coord)
            return new[] { map.SecondBossMapPoint };
        if (last.row == map.GetRowCount() - 1)
            return new[] { map.BossMapPoint };
        var point = map.GetPoint(last);
        return point == null ? new[] { map.StartingMapPoint } : MapTravel.GetTravelablePointsFrom(s, point);
    }
}
