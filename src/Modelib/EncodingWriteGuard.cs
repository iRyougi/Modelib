using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Sts2Headless;

namespace Modelib;

/// <summary>
/// Protects live game objects across the entire frame-capture window (candidate generation + Observation.Build).
/// Snapshots W1-W5 fields, isolates W9 upgraded-copy clone delegate notifications, restores exact references/versions/values
/// in finally, and asserts zero unexpected mutations on live non-whitelisted state.
/// </summary>
internal static class EncodingWriteGuard
{
    private const BindingFlags NonPublicInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    private static readonly FieldInfo? SurroundedFacingField =
        AccessTools.Field(typeof(SurroundedPower), "_facing");

    private static readonly FieldInfo ListItemsField =
        typeof(List<MonsterState>).GetField("_items", NonPublicInstance)
        ?? throw new MissingFieldException(typeof(List<MonsterState>).FullName, "_items");

    private static readonly FieldInfo ListSizeField =
        typeof(List<MonsterState>).GetField("_size", NonPublicInstance)
        ?? throw new MissingFieldException(typeof(List<MonsterState>).FullName, "_size");

    private static readonly FieldInfo ListVersionField =
        typeof(List<MonsterState>).GetField("_version", NonPublicInstance)
        ?? throw new MissingFieldException(typeof(List<MonsterState>).FullName, "_version");

    private static readonly FieldInfo? CardListVersionField =
        typeof(List<CardModel>).GetField("_version", NonPublicInstance);

    private static readonly FieldInfo CardDynamicVarsField =
        AccessTools.Field(typeof(CardModel), "_dynamicVars")
        ?? throw new MissingFieldException(typeof(CardModel).FullName, "_dynamicVars");

    private static readonly FieldInfo DynPreviewValueField =
        AccessTools.Field(typeof(DynamicVar), "_previewValue")
        ?? throw new MissingFieldException(typeof(DynamicVar).FullName, "_previewValue");

    private static readonly FieldInfo DynEnchantedValueField =
        AccessTools.Field(typeof(DynamicVar), "_enchantedValue")
        ?? throw new MissingFieldException(typeof(DynamicVar).FullName, "_enchantedValue");

    private static readonly FieldInfo LocStringVariablesField =
        AccessTools.Field(typeof(MegaCrit.Sts2.Core.Localization.LocString), "_variables")
        ?? throw new MissingFieldException(typeof(MegaCrit.Sts2.Core.Localization.LocString).FullName, "_variables");

    private static readonly FieldInfo? EnchantmentChangedField =
        AccessTools.DeclaredField(typeof(CardModel), "EnchantmentChanged");

    private static readonly FieldInfo? AfflictionChangedField =
        AccessTools.DeclaredField(typeof(CardModel), "AfflictionChanged");

    [ThreadStatic]
    private static bool _isActive;

    [ThreadStatic]
    private static bool _expectingUpgradedCopyDirectClone;

    [ThreadStatic]
    private static HashSet<CardModel>? _activeLiveCards;

    [ThreadStatic]
    private static int _notificationsDuringEncoding;

    [ThreadStatic]
    private static int _clonesIsolatedCount;

    private static bool _installed;
    private static bool _cloneIsolationPatched;

    public static bool IsActive => _isActive;

    public static void Install(Harmony harmony)
    {
        if (_installed) return;

        MethodInfo? upgradedCopyMethod = AccessTools.DeclaredMethod(typeof(Observation), "UpgradedCopy", new[] { typeof(CardModel) });
        MethodInfo? deepCloneMethod = AccessTools.DeclaredMethod(typeof(CardModel), "DeepCloneFields");
        MethodInfo? trackerNotifyMethod = AccessTools.DeclaredMethod(typeof(CombatStateTracker), "NotifyCombatStateChanged")
                                          ?? AccessTools.DeclaredMethod(typeof(CombatStateTracker), "OnCardValueChanged");

        if (upgradedCopyMethod != null && deepCloneMethod != null && EnchantmentChangedField != null && AfflictionChangedField != null)
        {
            harmony.Patch(
                upgradedCopyMethod,
                prefix: new HarmonyMethod(typeof(EncodingWriteGuard).GetMethod(nameof(BeforeUpgradedCopy), BindingFlags.NonPublic | BindingFlags.Static)!),
                finalizer: new HarmonyMethod(typeof(EncodingWriteGuard).GetMethod(nameof(AfterUpgradedCopy), BindingFlags.NonPublic | BindingFlags.Static)!));
            harmony.Patch(
                deepCloneMethod,
                prefix: new HarmonyMethod(typeof(EncodingWriteGuard).GetMethod(nameof(BeforeCardDeepCloneFields), BindingFlags.NonPublic | BindingFlags.Static)!));
            _cloneIsolationPatched = true;
        }

        if (trackerNotifyMethod != null)
        {
            harmony.Patch(
                trackerNotifyMethod,
                prefix: new HarmonyMethod(typeof(EncodingWriteGuard).GetMethod(nameof(OnTrackerNotifyDuringEncoding), BindingFlags.NonPublic | BindingFlags.Static)!));
        }

        _installed = true;
        Log.Info(
            $"[Modelib] EncodingWriteGuard installed on v0.114.0: " +
            $"UpgradedCopy={(upgradedCopyMethod != null)}, " +
            $"CardModel.DeepCloneFields={(deepCloneMethod != null)}, " +
            $"EnchantmentChangedField={(EnchantmentChangedField != null)}, " +
            $"AfflictionChangedField={(AfflictionChangedField != null)}, " +
            $"CombatStateTrackerHook={(trackerNotifyMethod?.Name ?? "none")}, " +
            $"cloneIsolationPatched={_cloneIsolationPatched}.");
    }

    private static void BeforeUpgradedCopy()
    {
        if (_isActive)
            _expectingUpgradedCopyDirectClone = true;
    }

    private static Exception? AfterUpgradedCopy(Exception? __exception)
    {
        _expectingUpgradedCopyDirectClone = false;
        return __exception;
    }

    private static void BeforeCardDeepCloneFields(CardModel __instance)
    {
        if (!_isActive || !_expectingUpgradedCopyDirectClone)
            return;

        // Consume flag immediately so ONLY the direct clone inside Observation.UpgradedCopy is isolated,
        // never any nested clone created by game callbacks.
        _expectingUpgradedCopyDirectClone = false;
        if (_activeLiveCards != null && _activeLiveCards.Contains(__instance))
            return;

        // Isolate ONLY the two notification fields (EnchantmentChanged & AfflictionChanged) on the direct UpgradedCopy clone
        // BEFORE DeepCloneFields calls EnchantInternal / AfflictInternal.
        EnchantmentChangedField?.SetValue(__instance, null);
        AfflictionChangedField?.SetValue(__instance, null);
        _clonesIsolatedCount++;
    }

    private static void OnTrackerNotifyDuringEncoding()
    {
        if (_isActive)
            _notificationsDuringEncoding++;
    }

    private sealed record StateLogSnapshot(
        MonsterMoveStateMachine Machine,
        List<MonsterState> LogRef,
        MonsterState[] ItemsRef,
        MonsterState[] ItemsCopy,
        int Size,
        int Version);

    private sealed record DynVarValueSnapshot(
        DynamicVar Var,
        decimal PreviewValue,
        decimal EnchantedValue);

    private sealed record CardDynSnapshot(
        CardModel Card,
        bool WasNull,
        DynamicVarSet? SetRef,
        List<DynVarValueSnapshot>? Vars,
        int UpgradeLevel,
        EnchantmentModel? EnchantmentRef,
        AfflictionModel? AfflictionRef);

    private sealed record CreatureFingerprint(
        Creature Creature,
        int CurrentHp,
        int MaxHp,
        int Block,
        bool IsAlive,
        (ModelId Id, int Amount)[] Powers);

    private sealed record PileFingerprint(
        CardPile Pile,
        CardModel[] Cards,
        int? ListVersion);

    public static T RunProtected<T>(
        RunState state,
        string stepTag,
        Func<T> func,
        IEnumerable<CardModel>? extraCards = null,
        Action<string>? onFatalSideEffect = null)
    {
        if (!_installed)
            throw new InvalidOperationException("EncodingWriteGuard 尚未初始化安装。");

        // W6 & W7 hard gate: never allow privileged, future_content, or oracle paths to execute.
        Observation.Privileged = false;
        Observation.FutureContent = false;
        Observation.Oracle = false;

        var me = state.Players[0];
        bool inCombat = CombatManager.Instance.IsInProgress && me.PlayerCombatState != null && me.Creature.CombatState != null;

        // 1. W1 & W2: SurroundedPower._facing
        SurroundedPower? surrounded = inCombat ? me.Creature.GetPower<SurroundedPower>() : null;
        object? savedFacing = (surrounded != null && SurroundedFacingField != null)
            ? SurroundedFacingField.GetValue(surrounded)
            : null;

        // 2. W3 & W4: MonsterMoveStateMachine.StateLog (reference + _items ref + _items copy + _size + _version)
        var stateLogSnaps = new List<StateLogSnapshot>();
        var creatureFingerprints = new List<CreatureFingerprint>();
        if (inCombat)
        {
            var cs = me.Creature.CombatState!;
            foreach (var cr in cs.Creatures)
            {
                var powers = cr.Powers.Select(p => (p.Id, p.Amount)).ToArray();
                creatureFingerprints.Add(new CreatureFingerprint(cr, cr.CurrentHp, cr.MaxHp, cr.Block, cr.IsAlive, powers));

                if (cr.Monster?.MoveStateMachine is { StateLog: List<MonsterState> log } msm)
                {
                    var itemsRef = (MonsterState[])ListItemsField.GetValue(log)!;
                    var itemsCopy = (MonsterState[])itemsRef.Clone();
                    int size = (int)ListSizeField.GetValue(log)!;
                    int version = (int)ListVersionField.GetValue(log)!;
                    stateLogSnaps.Add(new StateLogSnapshot(msm, log, itemsRef, itemsCopy, size, version));
                }
            }
        }
        else
        {
            var pcr = me.Creature;
            creatureFingerprints.Add(new CreatureFingerprint(pcr, pcr.CurrentHp, pcr.MaxHp, pcr.Block, pcr.IsAlive, Array.Empty<(ModelId, int)>()));
        }

        // 3. Collect all live cards & pile fingerprints (W5 + non-whitelisted card checks) — pure reads before try!
        var liveCards = new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
        var pileFingerprints = new List<PileFingerprint>();

        void TrackPile(CardPile pile)
        {
            var arr = pile.Cards.ToArray();
            int? ver = pile.Cards is List<CardModel> list && CardListVersionField != null
                ? (int)CardListVersionField.GetValue(list)!
                : null;
            pileFingerprints.Add(new PileFingerprint(pile, arr, ver));
            foreach (var c in arr)
                liveCards.Add(c);
        }

        TrackPile(me.Deck);
        if (inCombat && me.PlayerCombatState is { } pcs)
        {
            TrackPile(pcs.Hand);
            TrackPile(pcs.DrawPile);
            TrackPile(pcs.DiscardPile);
            TrackPile(pcs.ExhaustPile);
            TrackPile(pcs.PlayPile);
        }

        var pendingEventDescSwaps = new List<(Dictionary<string, object> Dict, List<KeyValuePair<string, object>> PreMerge, List<KeyValuePair<string, object>> FullPostMerge)>();
        if (!inCombat && state.CurrentRoom is EventRoom && RunManager.Instance.EventSynchronizer.GetLocalEvent() is { } ev)
        {
            foreach (var opt in ev.CurrentOptions)
            {
                if (opt.Description is { } desc && LiveHooks.TryGetPreMergeVariables(desc, out var preMerge) && preMerge != null)
                {
                    var dict = (Dictionary<string, object>)LocStringVariablesField.GetValue(desc)!;
                    pendingEventDescSwaps.Add((dict, preMerge, dict.ToList()));
                }

                if (opt.HoverTips == null) continue;
                foreach (var tip in opt.HoverTips)
                {
                    if (tip is MegaCrit.Sts2.Core.HoverTips.CardHoverTip cht && cht.Card != null)
                        liveCards.Add(cht.Card);
                }
            }
        }

        if (extraCards != null)
        {
            foreach (var extra in extraCards)
            {
                if (extra != null)
                    liveCards.Add(extra);
            }
        }

        var cardSnaps = new List<CardDynSnapshot>(liveCards.Count);
        foreach (var card in liveCards)
        {
            // If an enchanted or afflicted card could be cloned in UpgradedCopy and clone isolation wasn't patched, fail closed!
            if (!_cloneIsolationPatched && (card.Enchantment != null || card.Affliction != null))
                throw new InvalidOperationException("编码副作用无法撤回：当前版本未能隔离 CardModel.DeepCloneFields 的附魔/灾厄通知。");

            var dynSet = (DynamicVarSet?)CardDynamicVarsField.GetValue(card);
            if (dynSet == null)
            {
                cardSnaps.Add(new CardDynSnapshot(card, true, null, null, card.CurrentUpgradeLevel, card.Enchantment, card.Affliction));
            }
            else
            {
                var vars = new List<DynVarValueSnapshot>();
                foreach (var dv in dynSet.Values)
                {
                    decimal pv = (decimal)DynPreviewValueField.GetValue(dv)!;
                    decimal evVal = (decimal)DynEnchantedValueField.GetValue(dv)!;
                    vars.Add(new DynVarValueSnapshot(dv, pv, evVal));
                }
                cardSnaps.Add(new CardDynSnapshot(card, false, dynSet, vars, card.CurrentUpgradeLevel, card.Enchantment, card.Affliction));
            }
        }

        int savedGold = me.Gold;
        int? savedEnergy = inCombat ? me.PlayerCombatState!.Energy : null;
        int? savedStars = inCombat ? me.PlayerCombatState!.Stars : null;
        var savedRelics = me.Relics.ToArray();
        var savedPotions = me.PotionSlots.ToArray();

        _activeLiveCards = liveCards;
        _notificationsDuringEncoding = 0;
        _clonesIsolatedCount = 0;
        _expectingUpgradedCopyDirectClone = false;
        _isActive = true;

        var appliedEventDescRestores = new List<(Dictionary<string, object> Dict, List<KeyValuePair<string, object>> FullPostMerge)>();
        var restoreAndVerifyErrors = new List<Exception>();
        T result = default!;
        Exception? bodyException = null;

        try
        {
            // Protected from the very first write inside try so finally ALWAYS restores every mutation.
            foreach (var (dict, preMerge, postMerge) in pendingEventDescSwaps)
            {
                appliedEventDescRestores.Add((dict, postMerge));
                dict.Clear();
                foreach (var kv in preMerge)
                    dict[kv.Key] = kv.Value;
            }

            result = func();
        }
        catch (Exception ex)
        {
            bodyException = ex;
        }
        finally
        {
            _isActive = false;
            _expectingUpgradedCopyDirectClone = false;
            _activeLiveCards = null;
            Observation.RawDamagePreview = false;

            // Restore W1 & W2 without truncating later restores on error
            if (surrounded != null && SurroundedFacingField != null && savedFacing != null)
            {
                try
                {
                    SurroundedFacingField.SetValue(surrounded, savedFacing);
                }
                catch (Exception ex)
                {
                    restoreAndVerifyErrors.Add(ex);
                }
            }

            // Restore W3 & W4 per-monster without truncating later restores
            foreach (var s in stateLogSnaps)
            {
                try
                {
                    s.ItemsCopy.CopyTo(s.ItemsRef, 0);
                    ListItemsField.SetValue(s.LogRef, s.ItemsRef);
                    ListSizeField.SetValue(s.LogRef, s.Size);
                    ListVersionField.SetValue(s.LogRef, s.Version);
                }
                catch (Exception ex)
                {
                    restoreAndVerifyErrors.Add(ex);
                }
            }

            // Restore NEventOptionButton merged LocString variables per-option
            foreach (var (dict, postMerge) in appliedEventDescRestores)
            {
                try
                {
                    dict.Clear();
                    foreach (var kv in postMerge)
                        dict[kv.Key] = kv.Value;
                }
                catch (Exception ex)
                {
                    restoreAndVerifyErrors.Add(ex);
                }
            }

            // Restore W5 per-card without truncating later restores
            foreach (var cs in cardSnaps)
            {
                try
                {
                    if (cs.WasNull)
                    {
                        CardDynamicVarsField.SetValue(cs.Card, null);
                    }
                    else if (cs.SetRef != null && cs.Vars != null)
                    {
                        CardDynamicVarsField.SetValue(cs.Card, cs.SetRef);
                        foreach (var vs in cs.Vars)
                        {
                            DynPreviewValueField.SetValue(vs.Var, vs.PreviewValue);
                            DynEnchantedValueField.SetValue(vs.Var, vs.EnchantedValue);
                        }
                    }
                }
                catch (Exception ex)
                {
                    restoreAndVerifyErrors.Add(ex);
                }
            }

            // Always run post-encoding self-check even when bodyException occurred, retaining both classes of errors
            try
            {
                VerifyPostEncodingInvariants(
                    stepTag,
                    me,
                    inCombat,
                    surrounded,
                    savedFacing,
                    stateLogSnaps,
                    cardSnaps,
                    creatureFingerprints,
                    pileFingerprints,
                    savedGold,
                    savedEnergy,
                    savedStars,
                    savedRelics,
                    savedPotions);
            }
            catch (Exception ex)
            {
                restoreAndVerifyErrors.Add(ex);
            }
        }

        if (restoreAndVerifyErrors.Count > 0)
        {
            string fatalMsg = $"编码恢复或自检失败（{stepTag}）：{restoreAndVerifyErrors[0].Message}";
            onFatalSideEffect?.Invoke(fatalMsg);
            if (bodyException != null)
            {
                var combined = new List<Exception>(1 + restoreAndVerifyErrors.Count) { bodyException };
                combined.AddRange(restoreAndVerifyErrors);
                throw new AggregateException($"编码执行与恢复自检均发生错误（{stepTag}）：{bodyException.Message} | {fatalMsg}", combined);
            }

            if (restoreAndVerifyErrors.Count == 1)
                throw restoreAndVerifyErrors[0];
            throw new AggregateException(fatalMsg, restoreAndVerifyErrors);
        }

        if (bodyException != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(bodyException).Throw();

        return result;
    }

    private static void VerifyPostEncodingInvariants(
        string stepTag,
        MegaCrit.Sts2.Core.Entities.Players.Player me,
        bool inCombat,
        SurroundedPower? surrounded,
        object? savedFacing,
        List<StateLogSnapshot> stateLogSnaps,
        List<CardDynSnapshot> cardSnaps,
        List<CreatureFingerprint> creatureFingerprints,
        List<PileFingerprint> pileFingerprints,
        int savedGold,
        int? savedEnergy,
        int? savedStars,
        RelicModel[] savedRelics,
        PotionModel?[] savedPotions)
    {
        if (_notificationsDuringEncoding != 0)
            throw new InvalidOperationException($"编码副作用无法撤回（{stepTag}）：编码期间 CombatStateTracker 被唤醒 {_notificationsDuringEncoding} 次。");

        if (Observation.RawDamagePreview)
            throw new InvalidOperationException($"编码期自检失败（{stepTag}）：Observation.RawDamagePreview 未归位为 false。");

        if (Observation.Privileged || Observation.FutureContent || Observation.Oracle)
            throw new InvalidOperationException($"编码期自检失败（{stepTag}）：特权开关被意外开启。");

        if (surrounded != null && SurroundedFacingField != null && savedFacing != null)
        {
            object? curFacing = SurroundedFacingField.GetValue(surrounded);
            if (!Equals(curFacing, savedFacing))
                throw new InvalidOperationException($"编码期自检失败（{stepTag}）：W1/W2 SurroundedPower._facing 未还原。");
        }

        foreach (var s in stateLogSnaps)
        {
            if (!ReferenceEquals(s.Machine.StateLog, s.LogRef))
                throw new InvalidOperationException($"编码期自检失败（{stepTag}）：W3/W4 StateLog 实例引用变化。");
            var curItems = (MonsterState[])ListItemsField.GetValue(s.LogRef)!;
            int curSize = (int)ListSizeField.GetValue(s.LogRef)!;
            int curVer = (int)ListVersionField.GetValue(s.LogRef)!;
            if (!ReferenceEquals(curItems, s.ItemsRef) || curSize != s.Size || curVer != s.Version || !curItems.AsSpan().SequenceEqual(s.ItemsCopy))
                throw new InvalidOperationException($"编码期自检失败（{stepTag}）：W3/W4 StateLog 底层数组/长度/版本号未精确还原。");
        }

        foreach (var cs in cardSnaps)
        {
            var curSet = (DynamicVarSet?)CardDynamicVarsField.GetValue(cs.Card);
            if (cs.WasNull)
            {
                if (curSet != null)
                    throw new InvalidOperationException($"编码期自检失败（{stepTag}）：W5 卡牌 {cs.Card.Id.Entry} 原本为空的 _dynamicVars 未还原为 null。");
            }
            else
            {
                if (!ReferenceEquals(curSet, cs.SetRef))
                    throw new InvalidOperationException($"编码期自检失败（{stepTag}）：W5 卡牌 {cs.Card.Id.Entry} _dynamicVars 引用变化。");
                foreach (var vs in cs.Vars!)
                {
                    decimal curPv = (decimal)DynPreviewValueField.GetValue(vs.Var)!;
                    decimal curEv = (decimal)DynEnchantedValueField.GetValue(vs.Var)!;
                    if (curPv != vs.PreviewValue || curEv != vs.EnchantedValue)
                        throw new InvalidOperationException($"编码期自检失败（{stepTag}）：W5 卡牌 {cs.Card.Id.Entry} DynamicVar 预览值未还原。");
                }
            }

            if (cs.Card.CurrentUpgradeLevel != cs.UpgradeLevel
                || !ReferenceEquals(cs.Card.Enchantment, cs.EnchantmentRef)
                || !ReferenceEquals(cs.Card.Affliction, cs.AfflictionRef))
            {
                throw new InvalidOperationException($"编码期自检失败（{stepTag}）：清单之外的卡牌属性被改写（{cs.Card.Id.Entry}）。");
            }
        }

        // Non-whitelisted live state checks ("清单之外的字段被改 → 停")
        if (me.Gold != savedGold)
            throw new InvalidOperationException($"编码期自检失败（{stepTag}）：清单之外的金币字段被改写。");
        if (inCombat && (me.PlayerCombatState!.Energy != savedEnergy || me.PlayerCombatState.Stars != savedStars))
            throw new InvalidOperationException($"编码期自检失败（{stepTag}）：清单之外的能量/星字段被改写。");

        if (!me.Relics.SequenceEqual(savedRelics, ReferenceEqualityComparer.Instance))
            throw new InvalidOperationException($"编码期自检失败（{stepTag}）：清单之外的遗物列表被改写。");
        if (!me.PotionSlots.SequenceEqual(savedPotions, ReferenceEqualityComparer.Instance))
            throw new InvalidOperationException($"编码期自检失败（{stepTag}）：清单之外的药水槽被改写。");

        foreach (var cf in creatureFingerprints)
        {
            var cr = cf.Creature;
            if (cr.CurrentHp != cf.CurrentHp || cr.MaxHp != cf.MaxHp || cr.Block != cf.Block || cr.IsAlive != cf.IsAlive)
                throw new InvalidOperationException($"编码期自检失败（{stepTag}）：清单之外的生物血甲状态被改写。");
            var curPowers = cr.Powers.Select(p => (p.Id, p.Amount)).ToArray();
            if (!curPowers.AsSpan().SequenceEqual(cf.Powers))
                throw new InvalidOperationException($"编码期自检失败（{stepTag}）：清单之外的生物能力列表被改写。");
        }

        foreach (var pf in pileFingerprints)
        {
            var curCards = pf.Pile.Cards.ToArray();
            if (!curCards.AsSpan().SequenceEqual(pf.Cards))
                throw new InvalidOperationException($"编码期自检失败（{stepTag}）：清单之外的牌堆 {pf.Pile.Type} 序列被改写。");
            if (pf.ListVersion.HasValue && pf.Pile.Cards is List<CardModel> list && CardListVersionField != null)
            {
                int curVer = (int)CardListVersionField.GetValue(list)!;
                if (curVer != pf.ListVersion.Value)
                    throw new InvalidOperationException($"编码期自检失败（{stepTag}）：清单之外的牌堆 {pf.Pile.Type} _version 被改写。");
            }
        }

        Log.Info(
            $"[Modelib] EncodingWriteGuard self-check PASS ({stepTag}): " +
            $"cards={cardSnaps.Count}, stateLogs={stateLogSnaps.Count}, clonesIsolated={_clonesIsolatedCount}, trackerNotifications=0.");
    }
}
