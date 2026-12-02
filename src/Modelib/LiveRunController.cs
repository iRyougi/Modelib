using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;
using MegaCrit.Sts2.Core.Unlocks;
using Sts2Headless;

using Modelib.Adapters;
using Modelib.Protocol;
using Modelib.Session;

namespace Modelib;

/// <summary>
/// Orchestrates standard-run startup on the GUI client, top-level screen readiness checks across all 13 DecisionKinds,
/// single-submission action execution, and EncodingWriteGuard-protected frame building.
/// </summary>
internal static class LiveRunController
{
    private const int DefaultStepReadyTimeoutMs = 25_000;

    private static readonly FieldInfo OverlayListField =
        AccessTools.Field(typeof(NOverlayStack), "_overlays")
        ?? throw new MissingFieldException(typeof(NOverlayStack).FullName, "_overlays");

    private static readonly FieldInfo CrystalEntityField =
        AccessTools.Field(typeof(NCrystalSphereScreen), "_entity")
        ?? throw new MissingFieldException(typeof(NCrystalSphereScreen).FullName, "_entity");

    private static readonly FieldInfo CrystalProceedField =
        AccessTools.Field(typeof(NCrystalSphereScreen), "_proceedButton")
        ?? throw new MissingFieldException(typeof(NCrystalSphereScreen).FullName, "_proceedButton");

    private static readonly MethodInfo CrystalProceedPressedMethod =
        AccessTools.Method(typeof(NCrystalSphereScreen), "OnProceedButtonPressed")
        ?? throw new MissingMethodException(typeof(NCrystalSphereScreen).FullName, "OnProceedButtonPressed");

    private static readonly FieldInfo TreasureCollectionOpenField =
        AccessTools.Field(typeof(NTreasureRoom), "_isRelicCollectionOpen")
        ?? throw new MissingFieldException(typeof(NTreasureRoom).FullName, "_isRelicCollectionOpen");

    private static readonly MethodInfo TreasureOpenChestPressedMethod =
        AccessTools.Method(typeof(NTreasureRoom), "OnChestButtonReleased")
        ?? throw new MissingMethodException(typeof(NTreasureRoom).FullName, "OnChestButtonReleased");

    private static readonly FieldInfo FuturePotionCardTypesField =
        AccessTools.Field(typeof(TheFutureOfPotions), "_cardTypes")
        ?? throw new MissingFieldException(typeof(TheFutureOfPotions).FullName, "_cardTypes");

    private static readonly FieldInfo MapScreenMapField =
        AccessTools.Field(typeof(NMapScreen), "_map")
        ?? throw new MissingFieldException(typeof(NMapScreen).FullName, "_map");

    private static readonly FieldInfo MapScreenPointsDictField =
        AccessTools.Field(typeof(NMapScreen), "_mapPointDictionary")
        ?? throw new MissingFieldException(typeof(NMapScreen).FullName, "_mapPointDictionary");

    private static readonly FieldInfo RewardsScreenButtonsField =
        AccessTools.Field(typeof(NRewardsScreen), "_rewardButtons")
        ?? throw new MissingFieldException(typeof(NRewardsScreen).FullName, "_rewardButtons");

    private static readonly PropertyInfo AncientIsOnLastLineProp =
        AccessTools.Property(typeof(NAncientEventLayout), "IsDialogueOnLastLine")
        ?? throw new MissingMemberException(typeof(NAncientEventLayout).FullName, "IsDialogueOnLastLine");

    private static readonly FieldInfo AncientDialogueHitboxField =
        AccessTools.Field(typeof(NAncientEventLayout), "_dialogueHitbox")
        ?? throw new MissingFieldException(typeof(NAncientEventLayout).FullName, "_dialogueHitbox");

    private static readonly MethodInfo AncientHitboxClickedMethod =
        AccessTools.Method(typeof(NAncientEventLayout), "OnDialogueHitboxClicked")
        ?? throw new MissingMethodException(typeof(NAncientEventLayout).FullName, "OnDialogueHitboxClicked");

    private static readonly HashSet<string> ExcludedEventOptionKeys = new(StringComparer.Ordinal)
    {
        "TRIAL.pages.REJECT.options.DOUBLE_DOWN",
    };

    private static readonly HashSet<object> DismissedOverlays = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<Type, FieldInfo?> RelicActivatingFields = new();

    private static bool IsRelicActivatingVisuals(RelicModel relic)
    {
        Type t = relic.GetType();
        if (!RelicActivatingFields.TryGetValue(t, out FieldInfo? fi))
        {
            fi = t.GetField("_isActivating", BindingFlags.Instance | BindingFlags.NonPublic);
            RelicActivatingFields[t] = fi;
        }
        return fi != null && fi.FieldType == typeof(bool) && (bool)fi.GetValue(relic)!;
    }

    private static RunSession? _session;
    private static Decision? _currentDecision;
    private static Task? _autoRoomTask;
    private static IObservationEncoder? _encoder;
    /// <summary>Whether frames of the current run carry visible_state (fixed at reset from the hello capabilities).</summary>
    private static bool _visibleState;
    /// <summary>The current session took over a run after its first map node (attach): run-history features are partial.</summary>
    private static bool _attachedMidRun;
    /// <summary>Decision kinds the model handles (reset/attach "kinds"); null = all. Others are left to the player.</summary>
    private static HashSet<string>? _scope;
    /// <summary>The model is waiting while the player handles a decision outside its scope.</summary>
    internal static bool WaitingForPlayer { get; private set; }
    /// <summary>Header JSON of the frame the model has not answered yet (for ModelibApi), null otherwise.</summary>
    internal static string? CurrentHeaderJson { get; private set; }

    private static readonly string[] ScopableKinds =
        { "Combat", "CardSelect", "CardReward", "Bundle", "Rewards", "Event", "RestSite", "Shop", "Treasure", "Minigame", "Map" };

    private static HashSet<string>? ParseScope(JsonElement req)
    {
        if (!req.TryGetProperty("kinds", out var k) || k.ValueKind == JsonValueKind.Null) return null;
        if (k.ValueKind != JsonValueKind.Array || k.GetArrayLength() == 0)
            throw new ArgumentException("\"kinds\" 必须是非空的决策类型数组。");
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in k.EnumerateArray())
        {
            string? name = e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            if (name == null || !ScopableKinds.Contains(name))
                throw new ArgumentException($"\"kinds\" 里有未知决策类型 {e.GetRawText()}（可选：{string.Join("、", ScopableKinds)}）。");
            set.Add(name);
        }
        return set;
    }

    /// <summary>
    /// Whether the model answers this decision. GameOver and Stuck always go to the model. CardSelect does too: while a
    /// session is active the bridge answers the game's card-selection popups itself, so the player could not.
    /// </summary>
    private static bool InScope(ReadyKind k) =>
        _scope == null || k is ReadyKind.GameOver or ReadyKind.Stuck or ReadyKind.CardSelect
        || _scope.Contains(k == ReadyKind.FakeMerchantShop ? "Shop" : k.ToString());
    private static List<JsonElement>? _currentDescriptors;
    private static volatile string? _unrecoverableFault;
    private static volatile string? _recoverableCleanupFault;

    public static bool HasActiveSession => _session != null;
    public static string? UnrecoverableFault => _unrecoverableFault;
    public static string? StickyCleanupFault => _unrecoverableFault ?? _recoverableCleanupFault;

    /// <summary>
    /// Locks an unrecoverable side-effect / process-level fault (e.g. EncodingWriteGuard restore failure).
    /// NEVER cleared by abort_run or returning to main menu — requires full client restart.
    /// </summary>
    public static void RecordUnrecoverableFault(string fault)
    {
        if (string.IsNullOrWhiteSpace(fault)) return;
        _unrecoverableFault = fault;
        Log.Error($"[Modelib] UNRECOVERABLE fault locked until client restart: {fault}");
    }

    public static void RecordStickyCleanupFault(string fault)
    {
        if (string.IsNullOrWhiteSpace(fault)) return;
        _recoverableCleanupFault = fault;
        Log.Error($"[Modelib] Recoverable cleanup fault recorded: {fault}");
    }

    public static void ClearRecoverableCleanupFault() => _recoverableCleanupFault = null;

    /// <summary>
    /// Validates all reset parameters synchronously BEFORE touching DedupBySeq cache so unsupported flags
    /// (replay, reseed, branch, snapshots, privileged, future_content, oracle, act_start, etc.) are always rejected.
    /// </summary>
    public static void ValidateResetRequest(JsonElement req)
    {
        if (req.TryGetProperty("snapshots", out var snProp) && snProp.ValueKind == JsonValueKind.True)
            throw new NotSupportedException("不支持: snapshots");
        if (req.TryGetProperty("privileged", out var privProp) && privProp.ValueKind == JsonValueKind.True)
            throw new NotSupportedException("不支持: privileged");
        if (req.TryGetProperty("future_content", out var fcProp) && fcProp.ValueKind == JsonValueKind.True)
            throw new NotSupportedException("不支持: future_content");
        if (req.TryGetProperty("oracle", out var orcProp) && orcProp.ValueKind == JsonValueKind.True)
            throw new NotSupportedException("不支持: oracle");
        if (req.TryGetProperty("act_start", out var astProp) && astProp.ValueKind != JsonValueKind.Null && astProp.ValueKind != JsonValueKind.Undefined)
            throw new NotSupportedException("不支持: act_start");
        if (req.TryGetProperty("replay", out _) || req.TryGetProperty("reseed", out _) || req.TryGetProperty("branch", out _))
            throw new NotSupportedException("不支持: replay/reseed/branch");

        string mode = req.TryGetProperty("mode", out var modeProp) && modeProp.ValueKind == JsonValueKind.String
            ? modeProp.GetString()!
            : "run";
        if (!string.Equals(mode, "run", StringComparison.Ordinal))
            throw new NotSupportedException($"不支持的开局 mode: {mode}（仅支持标准整局 run）。");

        string gameModeStr = req.TryGetProperty("game_mode", out var gmProp) && gmProp.ValueKind == JsonValueKind.String
            ? gmProp.GetString()!.ToLowerInvariant()
            : "standard";
        if (!string.Equals(gameModeStr, "standard", StringComparison.Ordinal))
            throw new NotSupportedException($"不支持的 game_mode: {gameModeStr}（仅支持 standard）。");

        if (req.TryGetProperty("bonus_hp", out var bhpProp) && bhpProp.ValueKind == JsonValueKind.Number && bhpProp.GetInt32() != 0)
            throw new NotSupportedException("不支持非零 bonus_hp。");

        if (!req.TryGetProperty("character", out var chProp) || chProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(chProp.GetString()))
            throw new ArgumentException("reset 缺少有效的 character。");
        if (!req.TryGetProperty("ascension", out var ascProp) || ascProp.ValueKind != JsonValueKind.Number || !ascProp.TryGetInt32(out _))
            throw new ArgumentException("reset 缺少整数 ascension。");
        if (!req.TryGetProperty("seed", out var seedProp) || seedProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(seedProp.GetString()))
            throw new ArgumentException("reset 缺少非空 seed。");
        ProtocolV1.RejectFieldsMovedToHello(req);
    }

    /// <summary>A step names its candidate either by index ("action") or by candidate descriptor ("descriptor"), not both.</summary>
    public static void ValidateStepRequest(JsonElement req)
    {
        bool hasAction = req.TryGetProperty("action", out var actProp);
        bool hasDescriptor = req.TryGetProperty("descriptor", out var descProp);
        if (hasAction == hasDescriptor)
            throw new ArgumentException("step 请求必须且只能携带 \"action\"（整数下标）或 \"descriptor\"（候选描述符）之一。");
        if (hasAction && (actProp.ValueKind != JsonValueKind.Number || !actProp.TryGetInt32(out _)))
            throw new ArgumentException("step 的 \"action\" 必须是整数。");
        if (hasDescriptor && descProp.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("step 的 \"descriptor\" 必须是对象。");
    }

    public static async Task<byte[]> ResetOnMainThreadAsync(JsonElement req, IObservationEncoder encoder, bool visibleState)
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("ResetOnMainThreadAsync 必须在主线程调用。");

        // 1. Version check (Plan §3.1)
        string gameVersion = ReleaseInfoManager.Instance.ReleaseInfo?.Version ?? "unknown";
        if (!string.Equals(gameVersion, BridgeServer.ExpectedGameVersion, StringComparison.Ordinal))
            throw new InvalidOperationException($"游戏版本不符：当前 {gameVersion}，期望 {BridgeServer.ExpectedGameVersion}，拒绝 reset。");

        // 2. Reject unsupported features explicitly (Plan §1 Invariants 1 & 4)
        ValidateResetRequest(req);

        string characterId = req.GetProperty("character").GetString()!;
        int ascension = req.GetProperty("ascension").GetInt32();
        string seed = req.GetProperty("seed").GetString()!;

        if (!SaveManager.Instance.IsProfileInitialized)
            throw new InvalidOperationException("存档尚未完成初始化，无法 reset。");

        // 3. If previous run finished on GameOver screen, return cleanly to NMainMenu first
        if (NGame.Instance != null && NGame.Instance.MainMenu == null)
        {
            var prevState = RunManager.Instance.DebugOnlyGetState();
            if (prevState is { IsGameOver: true })
            {
                DisposeCurrentSession();
                LiveHooks.ResetRunTrackers();
                await NGame.Instance.ReturnToMainMenu();
                await MainThreadDispatcher.NextFrameAsync();
            }
        }

        if (RunManager.Instance.IsInProgress || RunManager.Instance.DebugOnlyGetState() != null)
            throw new InvalidOperationException("当前存在进行中的对局，reset 只允许在主菜单无对局时执行。");
        var topScreen = ActiveScreenContext.Instance.GetCurrentScreen();
        if (topScreen is not NMainMenu)
            throw new InvalidOperationException($"当前顶层界面为 {topScreen?.GetType().FullName ?? "<null>"}，reset 只允许在主菜单（NMainMenu）执行。");

        // 4. Require and restore fixed clean starting profile before starting run & install hooks/vocab
        // Client mode (D22): nothing of Modelib's own is written to the player's profile.
        if (ModelibMode.Isolated)
        {
            UnlockService.AssertIsolatedWriteTargets();
            UnlockService.RestoreStartProfileOrThrow();
        }
        else if (TestSpeed.Instant || TestSpeed.TimeScale != 1.0)
        {
            throw new NotSupportedException("正式客户端模式不支持测试加速（MODELIB_TEST_FAST_MODE / MODELIB_TEST_TIMESCALE）。");
        }
        LiveHooks.EnsureInstalled();

        // Apply built-in user preference settings (Fast mode, no screenshake, no text effects;
        // upload_data=false is pre-written on disk in isolated prefs.save by run_live_macos.sh / run_live_windows.ps1)
        if (ModelibMode.Isolated && SaveManager.Instance.PrefsSave is { } prefs)
        {
            // 默认 Fast；测试加速见 TestSpeed（比赛模式下拒绝）
            prefs.FastMode = TestSpeed.ResolveAndApplyOrThrow();
            prefs.ScreenShakeOptionIndex = 0;
            prefs.TextEffectsEnabled = false;
        }

        if (ModelibMode.Isolated)
        {
            var unlockSummary = UnlockService.TryBuildSummary();
            if (unlockSummary is not { AllUnlocked: true })
                throw new InvalidOperationException("隔离存档尚未处于全解锁状态，拒绝 reset。");
        }

        string runId = req.TryGetProperty("run_id", out var ridProp)
                       && ridProp.ValueKind == JsonValueKind.String
                       && !string.IsNullOrWhiteSpace(ridProp.GetString())
            ? ridProp.GetString()!
            : $"{seed}#{(req.TryGetProperty("seq", out var sqProp) && sqProp.TryGetInt64(out long sq) ? sq : 0)}";

        DisposeCurrentSession();
        LiveHooks.ResetRunTrackers();
        LiveHooks.ResetGameActionExceptions(runId);
        DismissedOverlays.Clear();
        _autoRoomTask = null;

        // 5. Apply frozen configuration (Server.cs:198-214); the observation part now comes from the hello adapter.
        _encoder = encoder;
        _visibleState = visibleState;
        _currentDescriptors = null;
        encoder.OnReset();
        ApplyRunOptions(req);
        _attachedMidRun = false;

        // 6. Create standard run via game's own NGame.Instance.StartNewSingleplayerRun with identical seed hash & act selection
        CharacterModel character = ModelDb.AllCharacters.FirstOrDefault(c => string.Equals(c.Id.Entry, characterId, StringComparison.Ordinal))
                                   ?? throw new ArgumentException($"未知角色: {characterId}");
        if (!ModelibMode.Isolated)
        {
            int maxAscension = SaveManager.Instance.Progress.GetStatsForCharacter(character.Id)?.MaxAscension ?? 0;
            if (ascension > maxAscension)
                throw new NotSupportedException($"这份存档的 {characterId} 只解锁到进阶 {maxAscension}，不能开进阶 {ascension}。");
        }
        UnlockState unlockState = SaveManager.Instance.GenerateUnlockStateFromProgress();
        var actRng = new Rng(StringHelper.GetDeterministicHashCode(seed), "act_selection");
        List<ActModel> acts = ActModel.GetRandomList(actRng, unlockState, isMultiplayer: false).ToList();
        Player player = Player.CreateForNewRun(character, unlockState, 1uL);

        var session = new RunSession();
        _session = session;

        try
        {
            Log.Info($"[Modelib] Starting standard singleplayer run: character={characterId}, ascension={ascension}, seed={seed}, acts={string.Join(",", acts.Select(a => a.Id.Entry))}.");
            MainThreadDiagnostics.SetWaitCondition($"StartNewSingleplayerRun(seed={seed})");
            await NGame.Instance!.StartNewSingleplayerRun(
                player,
                shouldSave: true,
                acts,
                Array.Empty<ModifierModel>(),
                seed,
                GameMode.Standard,
                isCustomGame: false,
                ascensionLevel: ascension);

            session.AttachRunSynchronizers();
            MainThreadDiagnostics.SetWaitCondition("reset:post-start-frame-1");
            await MainThreadDispatcher.NextFrameAsync();
            MainThreadDiagnostics.SetWaitCondition("reset:post-start-frame-2");
            await MainThreadDispatcher.NextFrameAsync();

            return await WaitAndBuildFrameAsync(session, "reset");
        }
        catch
        {
            DisposeCurrentSession();
            throw;
        }
    }

    /// <summary>reset/attach options: loop_cut, stall_turns, auto_gold, auto_relics (auto_relics needs the catalog).</summary>
    private static void ApplyRunOptions(JsonElement req)
    {
        RunSession.LoopCut = req.TryGetProperty("loop_cut", out var lcProp) && lcProp.ValueKind == JsonValueKind.True;
        RunSession.StallTurns = req.TryGetProperty("stall_turns", out var stProp) && stProp.ValueKind == JsonValueKind.Number
            ? stProp.GetInt32()
            : 0;
        RewardsFlow.AutoGold = !(req.TryGetProperty("auto_gold", out var agProp) && agProp.ValueKind == JsonValueKind.False);
        RewardsFlow.AutoRelics = !(req.TryGetProperty("auto_relics", out var arProp) && arProp.ValueKind == JsonValueKind.False);
        _scope = ParseScope(req);
        if (RewardsFlow.AutoRelics && !LiveHooks.CatalogLoaded)
            throw new NotSupportedException("auto_relics 需要 AlphaDefect 的 catalog（无负面遗物表）：" + LiveHooks.CatalogProblem + "；或在请求里写 \"auto_relics\": false。");
    }

    /// <summary>
    /// attach (decision D24): take control of the run in progress, however it was started (the game's own menu, a
    /// reset, a continued save), from its current decision. History the session counts from the start of a run (e.g.
    /// combats won) is missing when attaching after the first map node; frames then carry attached_mid_run = true.
    /// </summary>
    public static async Task<byte[]> AttachOnMainThreadAsync(JsonElement req, IObservationEncoder encoder, bool visibleState)
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("AttachOnMainThreadAsync 必须在主线程调用。");
        var state = RunManager.Instance.DebugOnlyGetState();
        if (!RunManager.Instance.IsInProgress || state == null || state.IsGameOver)
            throw new InvalidOperationException("没有进行中的对局可接管（先在游戏里开局或继续存档，或者用 reset 开新局）。");

        LiveHooks.EnsureInstalled();
        DisposeCurrentSession();
        LiveHooks.ResetRunTrackers();
        LiveHooks.ResetGameActionExceptions(req.TryGetProperty("run_id", out var rid) && rid.ValueKind == JsonValueKind.String ? rid.GetString()! : $"attach#{state.TotalFloor}");
        DismissedOverlays.Clear();
        _autoRoomTask = null;

        _encoder = encoder;
        _visibleState = visibleState;
        _currentDescriptors = null;
        encoder.OnReset();
        ApplyRunOptions(req);
        _attachedMidRun = state.VisitedMapCoords.Count > 0;

        var session = new RunSession();
        _session = session;
        try
        {
            session.AttachRunSynchronizers();
            await MainThreadDispatcher.NextFrameAsync();
            return await WaitAndBuildFrameAsync(session, "attach");
        }
        catch
        {
            DisposeCurrentSession();
            throw;
        }
    }

    /// <summary>release / ModelibApi.Release() / dropped connection in client mode: stop controlling; the run is left exactly as it is.</summary>
    public static void ReleaseOnMainThread()
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("ReleaseOnMainThread 必须在主线程调用。");
        DisposeCurrentSession();
        LiveHooks.ResetRunTrackers();
        DismissedOverlays.Clear();
        _autoRoomTask = null;
    }

    /// <summary>
    /// Error for a step whose session was released meanwhile (release, ModelibApi.CancelPlay / Release, the player's F8).
    /// Drivers recognise the fixed prefix "控制已交还玩家" and stop without abandoning the run.
    /// </summary>
    public const string ControlReturnedMessage = "控制已交还玩家（release / F8）：这一步没有下一帧，对局保持原样；要继续请重新 attach。";

    /// <summary>For the in-game status line: is a model controlling a run right now?</summary>
    public static bool ModelInControl => _session != null;

    public static async Task<byte[]> StepOnMainThreadAsync(JsonElement req)
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("StepOnMainThreadAsync 必须在主线程调用。");

        if (_session == null && RunManager.Instance.IsInProgress)
            throw new InvalidOperationException(ControlReturnedMessage);
        if (_session == null || _currentDecision == null)
            throw new InvalidOperationException("尚未 reset，无法执行 step。");

        // Resolve the candidate before consuming the decision, so a descriptor that matches nothing leaves it in place.
        int action = req.TryGetProperty("descriptor", out var wanted)
            ? ProtocolV1.MatchDescriptor(_currentDescriptors ?? throw new InvalidOperationException("当前决策没有候选描述符。"), wanted)
            : req.GetProperty("action").GetInt32();
        var session = _session;
        var decision = _currentDecision;
        string taken = action >= 0 && _currentDescriptors != null && action < _currentDescriptors.Count
            ? _currentDescriptors[action].GetRawText() : $"{{\"action\":{action}}}";
        _currentDecision = null;
        _currentDescriptors = null;
        CurrentHeaderJson = null;

        // Execute candidate exactly once on the Godot main thread
        string choiceLabel = action >= 0 && action < decision.Choices.Count ? decision.Choices[action].Label : $"idx={action}";
        MainThreadDiagnostics.SetWaitCondition($"session.Choose({decision.Kind}:{choiceLabel})");
        session.Choose(decision, action);
        ModelibApi.RaiseDecisionTaken(taken);

        // Advance at least 2 Godot frames so queued game actions / UI transitions begin before polling readiness
        MainThreadDiagnostics.SetWaitCondition($"step:{session.Steps}:post-choose-frame-1(after {decision.Kind}:{choiceLabel})");
        await MainThreadDispatcher.NextFrameAsync();
        MainThreadDiagnostics.SetWaitCondition($"step:{session.Steps}:post-choose-frame-2(after {decision.Kind}:{choiceLabel})");
        await MainThreadDispatcher.NextFrameAsync();

        return await WaitAndBuildFrameAsync(session, $"step:{session.Steps}");
    }

    public static async Task AbortAndCleanupOnDisconnectAsync(bool throwOnError = false, bool keepRun = false)
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("AbortAndCleanupOnDisconnectAsync 必须在主线程调用。");

        if (keepRun)
        {
            // Client mode: a dropped driver only gives control back to the player; the run stays (it can be re-attached).
            ReleaseOnMainThread();
            return;
        }

        bool hadRun = _session != null || RunManager.Instance.IsInProgress || RunManager.Instance.DebugOnlyGetState() != null;
        DisposeCurrentSession();
        LiveHooks.ResetRunTrackers();
        DismissedOverlays.Clear();
        _autoRoomTask = null;

        if (hadRun && NGame.Instance != null && NGame.Instance.MainMenu == null)
        {
            Log.Info("[Modelib] Aborting active/stale run and returning to main menu.");
            try
            {
                await NGame.Instance.ReturnToMainMenu();
                await MainThreadDispatcher.NextFrameAsync();
            }
            catch (Exception ex)
            {
                string msg = $"返回主菜单清理失败: {ex.GetBaseException().Message}";
                RecordStickyCleanupFault(msg);
                if (throwOnError)
                    throw new InvalidOperationException(msg, ex);
                return;
            }
        }

        if (RunManager.Instance.IsInProgress || RunManager.Instance.DebugOnlyGetState() != null || _session != null)
        {
            string msg = "清理后仍残留进行中的 RunState 或会话。";
            RecordStickyCleanupFault(msg);
            if (throwOnError)
                throw new InvalidOperationException(msg);
        }
    }

    private static void DisposeCurrentSession()
    {
        _currentDecision = null;
        _currentDescriptors = null;
        _encoder = null;
        _visibleState = false;
        _scope = null;
        WaitingForPlayer = false;
        CurrentHeaderJson = null;
        if (_session != null)
        {
            _session.Dispose();
            _session = null;
        }
    }

    private enum ReadyKind
    {
        NotReady,
        Stuck,
        GameOver,
        CardSelect,
        CardReward,
        Bundle,
        Rewards,
        Minigame,
        Combat,
        Event,
        RestSite,
        Shop,
        FakeMerchantShop,
        Treasure,
        Map,
    }

    private static async Task<byte[]> WaitAndBuildFrameAsync(RunSession session, string tag)
    {
        var sw = Stopwatch.StartNew();
        int stableCount = 0;
        ReadyKind lastKind = ReadyKind.NotReady;
        string lastWaitReason = "initial";
        AbstractRoom? proceededRoom = null;

        ReadyKind settledKind;
        string settledReason = "";
        object? settledScreenNode = null;

        while (true)
        {
            var probe = ProbeReadiness(session, ref proceededRoom);
            if (probe.AutoAdvanced)
            {
                stableCount = 0;
                lastKind = ReadyKind.NotReady;
                MainThreadDiagnostics.SetWaitCondition($"{tag}:auto-advanced({probe.Detail})");
                await MainThreadDispatcher.NextFrameAsync();
                continue;
            }

            if (probe.Kind == ReadyKind.Stuck)
            {
                settledKind = ReadyKind.Stuck;
                settledReason = probe.Detail;
                settledScreenNode = null;
                break;
            }

            if (probe.Kind != ReadyKind.NotReady)
            {
                if (probe.Kind == lastKind)
                    stableCount++;
                else
                {
                    lastKind = probe.Kind;
                    stableCount = 1;
                }

                if (stableCount >= 2 && !InScope(probe.Kind))
                {
                    // Outside the model's scope: the player acts. No stuck timeout until an in-scope decision settles.
                    if (!WaitingForPlayer) Log.Info($"[Modelib] {probe.Kind} is outside the model's scope; waiting for the player.");
                    WaitingForPlayer = true;
                    stableCount = 0;
                    lastKind = ReadyKind.NotReady;
                    MainThreadDiagnostics.SetWaitCondition($"{tag}:player({probe.Kind})");
                    await MainThreadDispatcher.NextFrameAsync();
                    continue;
                }

                if (stableCount >= 2)
                {
                    WaitingForPlayer = false;
                    settledKind = probe.Kind;
                    settledReason = probe.Detail;
                    settledScreenNode = probe.ScreenNode;
                    break;
                }
                MainThreadDiagnostics.SetWaitCondition($"{tag}:stabilizing({probe.Kind},stable={stableCount}/2,{probe.Detail})");
            }
            else
            {
                lastKind = ReadyKind.NotReady;
                stableCount = 0;
                lastWaitReason = probe.Detail;
                MainThreadDiagnostics.SetWaitCondition($"{tag}:waiting({lastWaitReason},elapsed={sw.ElapsedMilliseconds}ms)");
            }

            if (!WaitingForPlayer && sw.ElapsedMilliseconds >= DefaultStepReadyTimeoutMs)
            {
                settledKind = ReadyKind.Stuck;
                settledReason = $"等待可决策界面超时（>{DefaultStepReadyTimeoutMs} ms）：最后状态={lastWaitReason}";
                Log.Error($"[Modelib] Stuck timeout at {tag}: {settledReason}");
                break;
            }

            await MainThreadDispatcher.NextFrameAsync();
        }

        if (!ReferenceEquals(session, _session))
            throw new InvalidOperationException(ControlReturnedMessage);
        var encoder = _encoder ?? throw new InvalidOperationException("尚未经 hello 选定观测适配器，无法取帧。");
        var (builtDecision, headerBytes, adapterBytes) = BuildFrameCore(
            session, settledKind, settledReason, settledScreenNode, tag, encoder, _visibleState,
            new Dictionary<string, object?> { ["attached_mid_run"] = _attachedMidRun });
        using (var doc = JsonDocument.Parse(headerBytes))
            _currentDescriptors = doc.RootElement.GetProperty("candidates").EnumerateArray().Select(e => e.Clone()).ToList();

        _currentDecision = builtDecision;
        CurrentHeaderJson = Encoding.UTF8.GetString(headerBytes);
        ModelibApi.RaiseDecisionReady(CurrentHeaderJson);
        Log.Info($"[Modelib] Frame ready ({tag}): kind={builtDecision.Kind}, choices={builtDecision.Choices.Count}, elapsedMs={sw.ElapsedMilliseconds}.");
        return ProtocolV1.FramePayload(headerBytes, adapterBytes);
    }

    /// <summary>
    /// Builds one frame for a settled decision: decision (inside EncodingWriteGuard), adapter bytes, visible_state if
    /// asked, candidate descriptors and the header. Shared by control frames and advice frames; changes no bridge state
    /// beyond the read-side surfaces the encoder needs (RewardsFlow.Pending, FakeScreens.CrystalSphere).
    /// </summary>
    private static (Decision decision, byte[] headerBytes, byte[] adapterBytes) BuildFrameCore(
        RunSession session, ReadyKind settledKind, string settledReason, object? settledScreenNode, string tag,
        IObservationEncoder encoder, bool wantState, Dictionary<string, object?> extraHeader)
    {
        var state = RunSession.State;

        // Prepare read-side session surfaces required BEFORE entering EncodingWriteGuard
        PendingRewards? activePendingRewards = null;
        FakeScreens.CrystalSphere = null;

        if (settledKind == ReadyKind.Rewards && settledScreenNode is NRewardsScreen rwScreen)
        {
            var rset = RewardsFlow.GetRewardsSet(rwScreen);
            activePendingRewards = new PendingRewards(rset, RewardsFlow.GetOrCreateAttempted(rset));
            RewardsFlow.Pending = activePendingRewards;
        }
        else
        {
            RewardsFlow.Pending = null;
        }

        if (settledKind == ReadyKind.Minigame && settledScreenNode is NCrystalSphereScreen csScreen)
        {
            FakeScreens.CrystalSphere = (CrystalSphereMinigame?)CrystalEntityField.GetValue(csScreen);
        }

        ThrowIfActionExecutorQueueFaulted();
        var extraCards = CollectExtraOfferedCards(session, settledKind, settledScreenNode, activePendingRewards);

        Decision builtDecision;
        byte[] adapterBytes;
        Dictionary<string, object?>? visibleState;
        try
        {
            (builtDecision, adapterBytes, visibleState) = EncodingWriteGuard.RunProtected(state, $"{tag}:{settledKind}", () =>
            {
                Decision d = settledKind switch
                {
                    ReadyKind.Stuck => new Decision(DecisionKind.Stuck) { Context = settledReason },
                    ReadyKind.GameOver => session.BuildGameOverDecision(),
                    ReadyKind.CardSelect when settledScreenNode is ReadOnlyCardSelectState roSel =>
                        session.BuildReadOnlyCardSelectDecision(roSel.Choice, roSel.SelectedIndices),
                    ReadyKind.CardSelect => session.BuildCardSelectDecision(session.Selector.Pending!),
                    ReadyKind.CardReward => session.BuildCardRewardDecision((NCardRewardSelectionScreen)settledScreenNode!),
                    ReadyKind.Bundle => session.BuildBundleDecision((NChooseABundleSelectionScreen)settledScreenNode!),
                    ReadyKind.Rewards => session.BuildRewardsDecision((NRewardsScreen)settledScreenNode!, activePendingRewards!),
                    ReadyKind.Minigame => session.BuildCrystalSphereDecision(FakeScreens.CrystalSphere!),
                    ReadyKind.Combat => session.BuildCombatDecision(),
                    ReadyKind.Event => session.BuildEventDecision(RunManager.Instance.EventSynchronizer.GetLocalEvent()!),
                    ReadyKind.RestSite => session.TryBuildRestDecision() ?? new Decision(DecisionKind.Stuck) { Context = "RestSite 选项为空" },
                    ReadyKind.Shop => session.BuildShopDecision((MerchantRoom)state.CurrentRoom!),
                    ReadyKind.FakeMerchantShop => session.BuildFakeMerchantDecision((FakeMerchant)RunManager.Instance.EventSynchronizer.GetLocalEvent()!),
                    ReadyKind.Treasure => session.BuildTreasureDecision((NTreasureRoom)settledScreenNode!),
                    ReadyKind.Map => session.BuildMapDecision(),
                    _ => new Decision(DecisionKind.Stuck) { Context = "未知就绪种类: " + settledKind },
                };

                byte[] bytes = encoder.Encode(session, d);
                // visible_state after the adapter: its preview refreshes are restored by the guard and cannot change the bytes.
                return (d, bytes, wantState ? VisibleState.Build(session, d, state) : null);
            }, extraCards, onFatalSideEffect: RecordUnrecoverableFault);
        }
        finally
        {
            if (settledScreenNode is ReadOnlyCardSelectState)
                session.ClearReadOnlyCardSelect();
        }

        // Descriptors only read ids and positions; built after the guard from the decision just encoded.
        var descriptors = CandidateDescriptors.Build(builtDecision, state);
        var header = new Dictionary<string, object?>
        {
            ["protocol"] = ProtocolV1.Name,
            ["adapter"] = encoder.Fingerprint,
            ["step"] = session.Steps,
            ["decision"] = new Dictionary<string, object?>
            {
                ["kind"] = builtDecision.Kind.ToString(),
                ["kind_id"] = (int)builtDecision.Kind,
                ["selected"] = builtDecision.Selected,
                ["context"] = builtDecision.Context,
            },
            ["descriptor_version"] = CandidateDescriptors.Version,
            ["candidates"] = descriptors,
        };
        foreach (var (k, v) in extraHeader) header[k] = v;
        if (visibleState != null) header["state"] = visibleState;
        byte[] headerBytes = JsonSerializer.SerializeToUtf8Bytes(header);
        return (builtDecision, headerBytes, adapterBytes);
    }

    // ---- Advice frames (decisions D25-D29): read the player's current decision without acting --------------------

    private static readonly HashSet<ReadyKind> AdviceKinds = new()
    {
        ReadyKind.Combat, ReadyKind.CardSelect, ReadyKind.Map, ReadyKind.CardReward, ReadyKind.Rewards,
        ReadyKind.Event, ReadyKind.RestSite, ReadyKind.Shop, ReadyKind.FakeMerchantShop, ReadyKind.Treasure,
    };

    private static RunSession? _probeSession;
    private static object? _probeRun;

    /// <summary>A read-only session for the current run (it never takes over the game's card-selection popups).</summary>
    private static RunSession ReadOnlySession()
    {
        var run = RunManager.Instance.DebugOnlyGetState();
        if (_probeSession == null || !ReferenceEquals(_probeRun, run))
        {
            _probeSession?.Dispose();
            _probeSession = new RunSession(readOnly: true);
            _probeRun = run;
        }
        return _probeSession;
    }

    private static ProbeResult ProbeReadOnly()
    {
        AbstractRoom? proceeded = null;
        _readOnlyProbe = true;
        try { return ProbeReadiness(ReadOnlySession(), ref proceeded); }
        finally { _readOnlyProbe = false; }
    }

    /// <summary>The decision in front of the player right now (main thread, read only); null when there is none.</summary>
    internal static string? PeekPlayerDecisionKind()
    {
        if (!RunManager.Instance.IsInProgress || RunManager.Instance.DebugOnlyGetState() == null) return null;
        if (NGame.IsMainThread()) LiveHooks.EnsureInstalled();
        var probe = ProbeReadOnly();
        return probe.Kind == ReadyKind.NotReady ? null : probe.Kind == ReadyKind.FakeMerchantShop ? "Shop" : probe.Kind.ToString();
    }

    /// <summary>
    /// Read-only snapshot of the player's current decision (main thread): same JSON header shape as a decision frame
    /// (<c>decision</c>, <c>candidates</c>, and <c>state</c> when <paramref name="includeVisibleState"/> is true).
    /// Returns null when no run is active, the model is in control, or the screen is between decisions.
    /// </summary>
    internal static string? SnapshotPlayerDecisionJson(bool includeVisibleState)
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("SnapshotPlayerDecisionJson 必须在主线程调用。");
        if (!RunManager.Instance.IsInProgress || RunManager.Instance.DebugOnlyGetState() == null)
            return null;
        if (_session != null && !WaitingForPlayer)
            return null;

        LiveHooks.EnsureInstalled();
        var probe = ProbeReadOnly();
        if (probe.Kind == ReadyKind.NotReady || !AdviceKinds.Contains(probe.Kind))
            return null;

        using var emptyParams = JsonDocument.Parse("{}");
        var noneEncoder = AdapterRegistry.Get("none").Adapter.Open(emptyParams.RootElement);
        var (_, headerBytes, _) = BuildFrameCore(
            ReadOnlySession(), probe.Kind, probe.Detail, probe.ScreenNode, "snapshot", noneEncoder, includeVisibleState,
            new Dictionary<string, object?>());
        return Encoding.UTF8.GetString(headerBytes);
    }

    /// <summary>
    /// Builds an advice frame for the player's current decision with the advisor's adapter (main thread). Returns an
    /// error string instead when the model controls the run, the adapter differs from the controlling one, there is no
    /// decision yet, or the decision kind is not supported for advice in this version.
    /// </summary>
    internal static (string? error, byte[]? payload, JsonElement decision, List<JsonElement>? candidates) BuildAdviceFrame(
        IObservationEncoder advisorEncoder, bool wantState, string requestId)
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("BuildAdviceFrame 必须在主线程调用。");
        if (!RunManager.Instance.IsInProgress || RunManager.Instance.DebugOnlyGetState() == null)
            return ("no_run", null, default, null);
        if (_session != null && !WaitingForPlayer)
            return ("model_in_control", null, default, null);
        IObservationEncoder encoder = advisorEncoder;
        if (_session != null)
        {
            // The AlphaDefect encoder keeps per-run state in statics: during a scoped run only the controlling adapter may encode.
            if (_encoder == null || _encoder.Fingerprint != advisorEncoder.Fingerprint)
                return ($"adapter_mismatch: 模型托管期间建议只能用控制连接的适配器（{_encoder?.Fingerprint}）", null, default, null);
            encoder = _encoder;
        }
        else
        {
            advisorEncoder.OnReset();
        }

        LiveHooks.EnsureInstalled();
        var probe = ProbeReadOnly();
        if (probe.Kind == ReadyKind.NotReady)
            return ("not_ready: " + probe.Detail, null, default, null);
        if (!AdviceKinds.Contains(probe.Kind))
            return ("unsupported: " + probe.Kind, null, default, null);

        var (_, headerBytes, adapterBytes) = BuildFrameCore(
            ReadOnlySession(), probe.Kind, probe.Detail, probe.ScreenNode, "advice", encoder, wantState,
            new Dictionary<string, object?> { ["advice"] = true, ["request_id"] = requestId });
        using var doc = JsonDocument.Parse(headerBytes);
        var decision = doc.RootElement.GetProperty("decision").Clone();
        var candidates = doc.RootElement.GetProperty("candidates").EnumerateArray().Select(e => e.Clone()).ToList();
        return (null, ProtocolV1.FramePayload(headerBytes, adapterBytes), decision, candidates);
    }

    private static List<CardModel> CollectExtraOfferedCards(
        RunSession session,
        ReadyKind kind,
        object? screenNode,
        PendingRewards? pendingRewards)
    {
        var cards = new List<CardModel>();
        if (session.Selecting is { } sel)
        {
            cards.AddRange(sel.Options);
        }
        if (kind == ReadyKind.CardSelect)
        {
            if (screenNode is ReadOnlyCardSelectState roSel)
                cards.AddRange(roSel.Choice.Options);
            else if (session.Selector.Pending is { } pc)
                cards.AddRange(pc.Options);
        }
        else if (kind == ReadyKind.CardReward && screenNode is NCardRewardSelectionScreen crScreen)
        {
            var (opts, _, _) = RunSession.InspectCardRewardScreen(crScreen);
            cards.AddRange(opts.Select(x => x.Card));
            if (RewardsFlow.ActiveSet is { } aset)
            {
                foreach (var r in aset.Rewards)
                {
                    if (r is CardReward other)
                        cards.AddRange(other.Cards);
                    else if (r is LinkedRewardSet linked)
                    {
                        foreach (var lr in linked.Rewards)
                            if (lr is CardReward lcr)
                                cards.AddRange(lcr.Cards);
                    }
                }
            }
        }
        else if (kind == ReadyKind.Bundle && screenNode is NChooseABundleSelectionScreen bScreen)
        {
            var (bundles, _) = RunSession.InspectBundleScreen(bScreen);
            foreach (var b in bundles)
                cards.AddRange(b);
        }
        else if (kind == ReadyKind.Rewards && pendingRewards != null)
        {
            foreach (var r in pendingRewards.Set.Rewards)
            {
                if (r is CardReward cr)
                    cards.AddRange(cr.Cards);
                else if (r is LinkedRewardSet linked)
                {
                    foreach (var lr in linked.Rewards)
                        if (lr is CardReward lcr)
                            cards.AddRange(lcr.Cards);
                }
            }
        }
        else if (kind == ReadyKind.Shop)
        {
            var inv = RunManager.Instance.MerchantSynchronizer.GetLocalInventory();
            foreach (var e in inv.AllEntries)
            {
                if (e is MerchantCardEntry { CreationResult.Card: { } shopCard })
                    cards.Add(shopCard);
            }
        }
        else if (kind == ReadyKind.FakeMerchantShop && RunManager.Instance.EventSynchronizer.GetLocalEvent() is FakeMerchant fm)
        {
            foreach (var e in fm.Inventory.AllEntries)
            {
                if (e is MerchantCardEntry { CreationResult.Card: { } fmCard })
                    cards.Add(fmCard);
            }
        }
        return cards;
    }

    private readonly record struct ProbeResult(
        ReadyKind Kind,
        string Detail,
        bool AutoAdvanced = false,
        object? ScreenNode = null);

    private static IOverlayScreen? FindTopUndismissedOverlay()
    {
        if (NOverlayStack.Instance is not { ScreenCount: > 0 } stack)
            return null;
        var list = (List<IOverlayScreen>)OverlayListField.GetValue(stack)!;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var ov = list[i];
            if (DismissedOverlays.Contains(ov))
                continue;
            if (ov is NRewardsScreen rws && RewardsFlow.IsDismissed(RewardsFlow.GetRewardsSet(rws)))
                continue;
            // The game opens the map only after the rewards screen's proceed; a rewards screen still under an open map is
            // finished even when this session did not see it closed (attach after the player or a released session).
            if (ov is NRewardsScreen && NMapScreen.Instance is { IsOpen: true })
                continue;
            return ov;
        }
        return null;
    }

    public static void ThrowIfActionExecutorQueueFaulted()
    {
        if (LiveHooks.ActionExecutorQueueFault is { } latchedEx)
        {
            Exception baseEx = latchedEx.GetBaseException();
            throw new InvalidOperationException(
                $"ActionExecutor 动作队列故障：{baseEx.GetType().Name}: {baseEx.Message}",
                latchedEx);
        }

        if (RunManager.Instance.ActionExecutor is { } executor)
        {
            Task queueTask = executor.FinishedExecutingActions();
            if (queueTask.IsFaulted)
            {
                Exception baseEx = queueTask.Exception!.GetBaseException();
                throw new InvalidOperationException(
                    $"ActionExecutor.FinishedExecutingActions 故障：{baseEx.GetType().Name}: {baseEx.Message}",
                    queueTask.Exception);
            }
            if (queueTask.IsCanceled)
            {
                throw new InvalidOperationException("ActionExecutor.FinishedExecutingActions 被意外取消。");
            }
        }
    }

    /// <summary>
    /// Top-level operable screen readiness dispatcher following RunSession.cs:396-443 priority order.
    /// </summary>
    /// <summary>
    /// Set while an advice frame is probed (decision D27): every place that would act on the game (auto rewards, proceed,
    /// open chest, advance dialogue) reports "not ready" instead, so the player's game is only read. Off on the control path.
    /// </summary>
    private static bool _readOnlyProbe;

    private static ProbeResult ReadOnlyBlocked(string what) => new(ReadyKind.NotReady, "read-only: " + what);

    private static ProbeResult ProbeReadiness(RunSession session, ref AbstractRoom? proceededRoom)
    {
        if (!_readOnlyProbe) TestSpeed.Reassert();
        // Propagate any ActionExecutor queue-level fault or action/reward/event/relic async failure immediately to caller
        ThrowIfActionExecutorQueueFaulted();

        if (session.CheckFault() is { } faultWhy)
            throw new InvalidOperationException(faultWhy);

        if (RewardsFlow.ConsumeTaskFault() is { } rwFault)
            throw new InvalidOperationException(rwFault);

        if (_autoRoomTask is { IsFaulted: true } af)
        {
            string msg = af.Exception!.GetBaseException().Message;
            _autoRoomTask = null;
            throw new InvalidOperationException("房间自动推进出错：" + msg);
        }
        if (_autoRoomTask is { IsCanceled: true })
        {
            _autoRoomTask = null;
            throw new InvalidOperationException("房间自动推进任务被意外取消。");
        }
        if (_autoRoomTask is { IsCompletedSuccessfully: true })
            _autoRoomTask = null;

        if (LiveHooks.LastRelicObtainTask is { IsFaulted: true } rf)
        {
            string msg = rf.Exception!.GetBaseException().Message;
            LiveHooks.LastRelicObtainTask = null;
            throw new InvalidOperationException("遗物获取任务出错：" + msg);
        }
        if (LiveHooks.LastRelicObtainTask is { IsCanceled: true })
        {
            LiveHooks.LastRelicObtainTask = null;
            throw new InvalidOperationException("遗物获取任务被意外取消。");
        }

        if (LiveHooks.PendingEventOptionTask is { IsFaulted: true } ef)
        {
            string msg = ef.Exception!.GetBaseException().Message;
            LiveHooks.PendingEventOptionTask = null;
            throw new InvalidOperationException("事件选项执行出错：" + msg);
        }
        if (LiveHooks.PendingEventOptionTask is { IsCanceled: true })
        {
            LiveHooks.PendingEventOptionTask = null;
            throw new InvalidOperationException("事件选项执行被意外取消。");
        }

        var state = RunManager.Instance.DebugOnlyGetState();
        if (state == null)
            return new ProbeResult(ReadyKind.NotReady, "RunState is null");

        // 1. GameOver check (RunSession.cs:418; waits for OnEnded postfix so outcome is definitive, and verifies ActionExecutor queue did not fault)
        if (state.IsGameOver)
        {
            ThrowIfActionExecutorQueueFaulted();
            if (!LiveHooks.LastRunVictory.HasValue)
                return new ProbeResult(ReadyKind.NotReady, "IsGameOver waiting for RunManager.OnEnded");
            return new ProbeResult(ReadyKind.GameOver, LiveHooks.LastRunVictory.Value ? "victory" : "defeat");
        }

        if (state.Players.Count > 0 && state.Players[0].Relics.Any(IsRelicActivatingVisuals))
            return new ProbeResult(ReadyKind.NotReady, "relic DoActivateVisuals still active");

        session.SyncRoomChange(state.CurrentRoom);

        // 2. Highest-priority nested CardSelect via AgentCardSelector (RunSession.cs:420)
        if (session.Selector.Pending is { } pc)
        {
            if (session.TryAutoResolveCardSelect(pc))
                return new ProbeResult(ReadyKind.NotReady, "auto-resolved forced CardSelect", AutoAdvanced: true);
            return new ProbeResult(ReadyKind.CardSelect, "card select pending", ScreenNode: pc);
        }

        // 3. Overlay stack screens (CardReward -> Bundle -> Rewards -> CrystalSphere Minigame)
        // Checked BEFORE _autoRoomTask so nested overlays spawned during auto-claimed treasure relics never deadlock.
        if (FindTopUndismissedOverlay() is { } topOverlay)
        {
            switch (topOverlay)
            {
                case NCardRewardSelectionScreen crScreen:
                {
                    if (!crScreen.IsNodeReady())
                        return new ProbeResult(ReadyKind.NotReady, "NCardRewardSelectionScreen not ready");
                    if (!RunSession.AreCardRewardHoldersReady(crScreen))
                        return new ProbeResult(ReadyKind.NotReady, "NCardRewardSelectionScreen holders not ready/clickable");
                    return new ProbeResult(ReadyKind.CardReward, "card reward ready", ScreenNode: crScreen);
                }

                case NChooseABundleSelectionScreen bScreen:
                {
                    if (!bScreen.IsNodeReady())
                        return new ProbeResult(ReadyKind.NotReady, "NChooseABundleSelectionScreen not ready");
                    var (_, tcs) = RunSession.InspectBundleScreen(bScreen);
                    if (tcs == null || tcs.Task.IsCompleted)
                        return new ProbeResult(ReadyKind.NotReady, "NChooseABundleSelectionScreen completed");
                    return new ProbeResult(ReadyKind.Bundle, "bundle screen ready", ScreenNode: bScreen);
                }

                case NRewardsScreen rwScreen:
                {
                    if (!rwScreen.IsNodeReady())
                        return new ProbeResult(ReadyKind.NotReady, "NRewardsScreen not ready");
                    if (RunManager.Instance.ActionExecutor.IsRunning || !RunManager.Instance.ActionQueueSet.IsEmpty)
                        return new ProbeResult(ReadyKind.NotReady, "NRewardsScreen waiting for action queue (e.g. DiscardPotion)");
                    if (!_readOnlyProbe && RewardsFlow.TryStepAutoRewards(rwScreen))
                        return new ProbeResult(ReadyKind.NotReady, "NRewardsScreen processing auto-rewards/claim");

                    var rset = RewardsFlow.GetRewardsSet(rwScreen);
                    var attempted = RewardsFlow.GetOrCreateAttempted(rset);
                    var probePending = new PendingRewards(rset, attempted);
                    if (RewardsScreenButtonsField.GetValue(rwScreen) is List<Godot.Control> rwButtons)
                    {
                        foreach (var ctrl in rwButtons)
                        {
                            if (!ctrl.IsNodeReady())
                                return new ProbeResult(ReadyKind.NotReady, "NRewardsScreen reward button not ready");
                        }
                    }
                    if ((!rset.DisallowSkipping || probePending.Available.Count == 0) && !RewardsFlow.IsProceedButtonEnabled(rwScreen))
                        return new ProbeResult(ReadyKind.NotReady, "NRewardsScreen proceed/skip button not enabled yet");

                    return new ProbeResult(ReadyKind.Rewards, "rewards screen ready", ScreenNode: rwScreen);
                }

                case NCrystalSphereScreen csScreen:
                {
                    if (!csScreen.IsNodeReady())
                        return new ProbeResult(ReadyKind.NotReady, "NCrystalSphereScreen not ready");
                    var entity = (CrystalSphereMinigame?)CrystalEntityField.GetValue(csScreen);
                    if (entity == null)
                        return new ProbeResult(ReadyKind.NotReady, "CrystalSphere entity null");
                    if (!entity.IsFinished)
                    {
                        if (session.HasPendingInflight)
                            return new ProbeResult(ReadyKind.NotReady, "CrystalSphere CellClicked still running");
                        return new ProbeResult(ReadyKind.Minigame, "CrystalSphere ready", ScreenNode: csScreen);
                    }

                    var proceedBtn = (NProceedButton?)CrystalProceedField.GetValue(csScreen);
                    if (_readOnlyProbe) return ReadOnlyBlocked("crystal sphere finished");
                    if (proceedBtn is { Visible: true, IsEnabled: true })
                    {
                        DismissedOverlays.Add(csScreen);
                        CrystalProceedPressedMethod.Invoke(csScreen, new object?[] { null });
                        return new ProbeResult(ReadyKind.NotReady, "CrystalSphere finished -> Proceed()", AutoAdvanced: true);
                    }
                    return new ProbeResult(ReadyKind.NotReady, "CrystalSphere finishing CompleteMinigame");
                }

                default:
                    if (_readOnlyProbe && NativeCardSelectInspector.IsCardSelectOverlay(topOverlay))
                    {
                        if (NativeCardSelectInspector.TryInspectOverlay(topOverlay, out var roOverlaySel, out string overlayWhy))
                            return new ProbeResult(ReadyKind.CardSelect, "native overlay card select ready", ScreenNode: roOverlaySel);
                        return new ProbeResult(ReadyKind.NotReady, overlayWhy);
                    }
                    return new ProbeResult(ReadyKind.NotReady, $"unhandled overlay active: {topOverlay.GetType().Name}");
            }
        }

        // Read-only advice path: in-combat NPlayerHand selection (FromHand / FromHandForDiscard / FromHandForUpgrade)
        // suspends inside ActionExecutor (PlayCardAction, UsePotionAction, turn-start/end hooks), so inspect it before
        // step 4's ActionExecutor.IsRunning and PlayPhase gates.
        if (_readOnlyProbe
            && CombatManager.Instance is { IsInProgress: true, IsOverOrEnding: false }
            && NCombatRoom.Instance is { Mode: CombatRoomMode.ActiveCombat, Ui.Hand: { IsInCardSelection: true } selHand })
        {
            if (NMapScreen.Instance is { IsOpen: true })
                return new ProbeResult(ReadyKind.NotReady, "map screen open over hand selection");
            if (state.Players.Count == 0 || state.Players[0].PlayerCombatState == null)
                return new ProbeResult(ReadyKind.NotReady, "player combat state null during hand selection");
            if (NativeCardSelectInspector.TryInspectHand(selHand, state.Players[0], out var roHandSel, out string handWhy))
                return new ProbeResult(ReadyKind.CardSelect, "native hand card select ready", ScreenNode: roHandSel);
            return new ProbeResult(ReadyKind.NotReady, handWhy);
        }

        if (_autoRoomTask is { IsCompleted: false })
            return new ProbeResult(ReadyKind.NotReady, "auto room task running");

        // 4. Combat readiness (RunSession.cs:425 + post-EndTurn new-turn / PlayPhase / hand operability checks)
        var cm = CombatManager.Instance;
        if (cm.IsInProgress || cm.IsStarting)
        {
            if (cm.IsStarting || !cm.IsInProgress)
                return new ProbeResult(ReadyKind.NotReady, "combat starting");
            if (cm.IsOverOrEnding)
                return new ProbeResult(ReadyKind.NotReady, "combat ending");
            if (cm.PlayerActionsDisabled || cm.IsEnemyTurnStarted || cm.EndingPlayerTurnPhaseOne || cm.EndingPlayerTurnPhaseTwo)
                return new ProbeResult(ReadyKind.NotReady, "player actions disabled or enemy/end-turn transition active");
            if (NMapScreen.Instance is { IsOpen: true })
                return new ProbeResult(ReadyKind.NotReady, "map screen still open over combat");

            var me = state.Players[0];
            if (me.PlayerCombatState is not { Phase: PlayerTurnPhase.Play } pcs || me.Creature.CombatState is not { } cState)
                return new ProbeResult(ReadyKind.NotReady, $"combat phase={me.PlayerCombatState?.Phase}");
            if (cState.CurrentSide != CombatSide.Player)
                return new ProbeResult(ReadyKind.NotReady, $"combat side={cState.CurrentSide}");
            if (ReferenceEquals(cState, session.EndedTurnCombat) && pcs.TurnNumber <= session.EndedTurnNumber)
                return new ProbeResult(ReadyKind.NotReady, $"waiting for new player turn (> {session.EndedTurnNumber}, cur={pcs.TurnNumber})");
            if (RunManager.Instance.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
                return new ProbeResult(ReadyKind.NotReady, $"synchronizer combatState={RunManager.Instance.ActionQueueSynchronizer.CombatState}");

            if (RunManager.Instance.ActionExecutor.IsRunning || !RunManager.Instance.ActionQueueSet.IsEmpty)
                return new ProbeResult(ReadyKind.NotReady, "combat action queue busy");
            if (me.Relics.Any(IsRelicActivatingVisuals))
                return new ProbeResult(ReadyKind.NotReady, "relic DoActivateVisuals still active");

            var combatRoom = NCombatRoom.Instance;
            if (combatRoom == null || combatRoom.Mode != CombatRoomMode.ActiveCombat || !ActiveScreenContext.Instance.IsCurrent(combatRoom))
                return new ProbeResult(ReadyKind.NotReady, $"NCombatRoom not active current screen (room={combatRoom != null}, mode={combatRoom?.Mode})");
            if (combatRoom.Ui?.Hand is not { InCardPlay: false, IsInCardSelection: false } hand
                || hand.CurrentMode is not (NPlayerHand.Mode.Play or NPlayerHand.Mode.None))
            {
                return new ProbeResult(ReadyKind.NotReady, $"NPlayerHand not operable (mode={combatRoom.Ui?.Hand?.CurrentMode}, inCardPlay={combatRoom.Ui?.Hand?.InCardPlay})");
            }

            return new ProbeResult(ReadyKind.Combat, "combat play ready");
        }

        // 5. Out-of-combat room transitions & action queue check
        if (RunManager.Instance.IsChangingRooms)
            return new ProbeResult(ReadyKind.NotReady, "changing rooms");
        if (RunManager.Instance.ActionExecutor.IsRunning || !RunManager.Instance.ActionQueueSet.IsEmpty)
            return new ProbeResult(ReadyKind.NotReady, "out-of-combat action queue busy");
        if (LiveHooks.LastRelicObtainTask is { IsCompleted: false })
            return new ProbeResult(ReadyKind.NotReady, "relic obtain task still running");

        // Read-only advice and player-handoff (attach / partial-control kinds): a fresh or non-controlling RunSession never
        // observed _roomLeft/_chestOpened when the player manually left a MerchantRoom, FakeMerchant, RestSiteRoom, EventRoom,
        // or TreasureRoom via Proceed() (which sets IsTravelEnabled=true and opens NMapScreen). Peeking at the map mid-room
        // leaves IsTravelEnabled=false, so ProbeMapScreen still reports NotReady.
        if (NMapScreen.Instance is { IsOpen: true } openMap && (_readOnlyProbe || openMap.IsTravelEnabled))
            return ProbeMapScreen(state, $"map open over {state.CurrentRoom?.GetType().Name ?? "null"}");

        // 6. Room-level dispatch (RunSession.cs:433-443)
        switch (state.CurrentRoom)
        {
            case EventRoom { CanonicalEvent: FakeMerchant } evRoom
                when RunManager.Instance.EventSynchronizer.GetLocalEvent() is FakeMerchant { StartedFight: false }:
            {
                if (!session.RoomLeft)
                {
                    if (NMapScreen.Instance is { IsOpen: true })
                        return new ProbeResult(ReadyKind.NotReady, "map open over FakeMerchant");
                    if (evRoom.LocalMutableEvent?.Node is not NFakeMerchant fmNode || !fmNode.IsNodeReady())
                        return new ProbeResult(ReadyKind.NotReady, "NFakeMerchant node not ready");
                    if (session.HasPendingInflight)
                        return new ProbeResult(ReadyKind.NotReady, "FakeMerchant purchase/potion inflight");
                    return new ProbeResult(ReadyKind.FakeMerchantShop, "FakeMerchant ready");
                }
                return ProceedToMapIfNeeded(state, state.CurrentRoom, ref proceededRoom, "FakeMerchant left");
            }

            case EventRoom:
            {
                if (LiveHooks.PendingEventOptionTask is { IsCompleted: false })
                    return new ProbeResult(ReadyKind.NotReady, "event option task still running");

                var localEv = RunManager.Instance.EventSynchronizer.GetLocalEvent();
                if (localEv == null)
                    return new ProbeResult(ReadyKind.NotReady, "local event is null");

                if (!localEv.IsFinished)
                {
                    if (NMapScreen.Instance is { IsOpen: true })
                        return new ProbeResult(ReadyKind.NotReady, "map open during unfinished event");

                    // Revision 9 A7: if POTION options already exist while _cardTypes is null, fail immediately instead of waiting for timeout!
                    if (localEv is TheFutureOfPotions fp
                        && localEv.CurrentOptions.Any(o => o.TextKey == "THE_FUTURE_OF_POTIONS.pages.INITIAL.options.POTION")
                        && FuturePotionCardTypesField.GetValue(fp) == null)
                    {
                        throw new InvalidOperationException("TheFutureOfPotions 已存在药水选项但 _cardTypes 仍为空，拒绝继续以免编码触发随机数抽签。");
                    }

                    var evRoom = NEventRoom.Instance;
                    if (evRoom?.Layout == null)
                        return new ProbeResult(ReadyKind.NotReady, "NEventRoom layout is null");

                    // Revision 9 A3: advance Ancient dialogue line-by-line via NAncientDialogueHitbox until IsDialogueOnLastLine
                    if (evRoom.Layout is NAncientEventLayout ancientLayout
                        && !(bool)AncientIsOnLastLineProp.GetValue(ancientLayout)!)
                    {
                        if (_readOnlyProbe) return ReadOnlyBlocked("ancient dialogue");
                        if (AncientDialogueHitboxField.GetValue(ancientLayout) is NAncientDialogueHitbox { Visible: true, IsEnabled: true } hitbox)
                        {
                            AncientHitboxClickedMethod.Invoke(ancientLayout, new object?[] { hitbox });
                            return new ProbeResult(ReadyKind.NotReady, $"advancing ancient dialogue ({localEv.Id.Entry})", AutoAdvanced: true);
                        }
                        return new ProbeResult(ReadyKind.NotReady, $"waiting for ancient dialogue hitbox ({localEv.Id.Entry})");
                    }

                    var clickableButtons = evRoom.Layout.OptionButtons
                        .Where(RunSession.IsEventOptionButtonClickable)
                        .ToList();
                    if (clickableButtons.Count == 0)
                        return new ProbeResult(ReadyKind.NotReady, "NEventRoom option buttons still animating/enabling");

                    foreach (var opt in localEv.CurrentOptions)
                    {
                        if (opt.IsLocked || ExcludedEventOptionKeys.Contains(opt.TextKey))
                            continue;
                        if (!clickableButtons.Any(b => ReferenceEquals(b.Option, opt)))
                            return new ProbeResult(ReadyKind.NotReady, $"NEventRoom button for {opt.TextKey} not enabled/clickable yet");
                    }

                    return new ProbeResult(ReadyKind.Event, localEv.Id.Entry);
                }

                // Finished event page: wait until the PROCEED NEventOptionButton has finished animating in and is clickable, then click via OptionButtonClicked
                if (NMapScreen.Instance is not { IsOpen: true })
                {
                    var evRoom = NEventRoom.Instance;
                    if (evRoom?.Layout != null)
                    {
                        if (!ReferenceEquals(proceededRoom, state.CurrentRoom))
                        {
                            var proceedBtn = evRoom.Layout.OptionButtons
                                .FirstOrDefault(b => RunSession.IsEventOptionButtonClickable(b) && b.Option is { IsProceed: true });
                            if (proceedBtn?.Option == null)
                                return new ProbeResult(ReadyKind.NotReady, $"finished event {localEv.Id.Entry} waiting for clickable PROCEED button");
                            if (_readOnlyProbe) return ReadOnlyBlocked("finished event");
                            proceededRoom = state.CurrentRoom;
                            Log.Info($"[Modelib] Finished event ({localEv.Id.Entry}); clicking PROCEED button via NEventRoom.OptionButtonClicked.");
                            evRoom.OptionButtonClicked(proceedBtn.Option, 0);
                            return new ProbeResult(ReadyKind.NotReady, $"finished event {localEv.Id.Entry} -> OptionButtonClicked(PROCEED)", AutoAdvanced: true);
                        }
                        return new ProbeResult(ReadyKind.NotReady, $"finished event {localEv.Id.Entry} waiting for NMapScreen to open");
                    }
                }

                return ProceedToMapIfNeeded(state, state.CurrentRoom, ref proceededRoom, $"finished event {localEv.Id.Entry}");
            }

            case RestSiteRoom:
            {
                if (session.HasPendingInflight)
                    return new ProbeResult(ReadyKind.NotReady, "rest site option inflight");
                var restRoom = NRestSiteRoom.Instance;
                if (restRoom == null || !restRoom.IsNodeReady())
                    return new ProbeResult(ReadyKind.NotReady, "NRestSiteRoom not ready");

                if (session.TryBuildRestDecision() != null)
                {
                    if (NMapScreen.Instance is { IsOpen: true })
                        return new ProbeResult(ReadyKind.NotReady, "map open over active RestSite");
                    return new ProbeResult(ReadyKind.RestSite, "rest site ready");
                }

                return ProceedToMapIfNeeded(state, state.CurrentRoom, ref proceededRoom, "rest site completed/left");
            }

            case MerchantRoom:
            {
                if (!session.RoomLeft)
                {
                    if (NMapScreen.Instance is { IsOpen: true })
                        return new ProbeResult(ReadyKind.NotReady, "map open over active MerchantRoom");
                    var mRoom = NMerchantRoom.Instance;
                    if (mRoom == null || !mRoom.IsNodeReady())
                        return new ProbeResult(ReadyKind.NotReady, "NMerchantRoom not ready");
                    if (session.HasPendingInflight)
                        return new ProbeResult(ReadyKind.NotReady, "shop purchase inflight");
                    return new ProbeResult(ReadyKind.Shop, "shop ready");
                }

                return ProceedToMapIfNeeded(state, state.CurrentRoom, ref proceededRoom, "merchant room left");
            }

            case TreasureRoom:
            {
                if (session.HasPendingInflight)
                    return new ProbeResult(ReadyKind.NotReady, "treasure relic pick inflight");

                var tRoom = NRun.Instance?.TreasureRoom;
                if (tRoom == null || !tRoom.IsNodeReady())
                    return new ProbeResult(ReadyKind.NotReady, "NTreasureRoom not ready");

                if (_readOnlyProbe && !session.ChestOpened)
                {
                    // A fresh read-only session does not know the chest state: read it from the room instead of opening it.
                    bool collectionOpen = (bool)TreasureCollectionOpenField.GetValue(tRoom)!;
                    var curRelics = RunManager.Instance.TreasureRoomRelicSynchronizer.CurrentRelics;
                    bool alreadyLooted = !collectionOpen && tRoom.ProceedButton is { IsEnabled: true } && (curRelics == null || curRelics.Count == 0);
                    if (!collectionOpen && !alreadyLooted) return ReadOnlyBlocked("treasure chest closed");
                    session.ChestOpened = true;
                }
                if (!session.ChestOpened)
                {
                    session.ChestOpened = true;
                    Log.Info("[Modelib] Opening chest in NTreasureRoom via OnChestButtonReleased.");
                    TreasureOpenChestPressedMethod.Invoke(tRoom, new object?[] { null });
                    return new ProbeResult(ReadyKind.NotReady, "opening treasure chest", AutoAdvanced: true);
                }

                if (!session.RelicDecided)
                {
                    bool isOpen = (bool)TreasureCollectionOpenField.GetValue(tRoom)!;
                    var sync = RunManager.Instance.TreasureRoomRelicSynchronizer;
                    var relics = sync.CurrentRelics;
                    if (!isOpen)
                    {
                        if (tRoom.ProceedButton is { IsEnabled: true } && (relics == null || relics.Count == 0))
                        {
                            session.RelicDecided = true;
                        }
                        else
                        {
                            return new ProbeResult(ReadyKind.NotReady, "waiting for treasure chest open / relics");
                        }
                    }
                    else if (relics == null || relics.Count == 0)
                    {
                        return new ProbeResult(ReadyKind.NotReady, "empty chest animation running");
                    }
                    else if (!_readOnlyProbe && RewardsFlow.AutoRelics && relics.Count == 1 && RewardsFlow.IsNoDownside(relics[0]))
                    {
                        Log.Info($"[Modelib] Auto-claiming single no-downside treasure relic {relics[0].Id.Entry}.");
                        _autoRoomTask = session.AutoClaimSingleTreasureRelicAsync(tRoom);
                        return new ProbeResult(ReadyKind.NotReady, "auto-claiming single treasure relic", AutoAdvanced: true);
                    }
                    else
                    {
                        return new ProbeResult(ReadyKind.Treasure, "treasure relic choice ready", ScreenNode: tRoom);
                    }
                }

                if (NMapScreen.Instance is not { IsOpen: true } && !ReferenceEquals(proceededRoom, state.CurrentRoom))
                {
                    if (_readOnlyProbe) return ReadOnlyBlocked("treasure finished");
                    proceededRoom = state.CurrentRoom;
                    RunManager.Instance.ProceedFromTerminalRewardsScreen();
                    return new ProbeResult(ReadyKind.NotReady, "treasure finished -> ProceedFromTerminalRewardsScreen", AutoAdvanced: true);
                }

                return ProbeMapScreen(state, "map after treasure");
            }

            default:
                return ProbeMapScreen(state, $"room={state.CurrentRoom?.GetType().Name}");
        }
    }

    private static ProbeResult ProceedToMapIfNeeded(RunState state, AbstractRoom currentRoom, ref AbstractRoom? proceededRoom, string label)
    {
        if (NMapScreen.Instance is not { IsOpen: true })
        {
            if (!ReferenceEquals(proceededRoom, currentRoom))
            {
                if (_readOnlyProbe) return ReadOnlyBlocked(label);
                proceededRoom = currentRoom;
                Log.Info($"[Modelib] Room finished ({label}); invoking RunManager.Proceed() to open map screen.");
                RunManager.Instance.Proceed();
                return new ProbeResult(ReadyKind.NotReady, $"{label} -> Proceed()", AutoAdvanced: true);
            }
            return new ProbeResult(ReadyKind.NotReady, $"{label} waiting for NMapScreen to open");
        }
        return ProbeMapScreen(state, $"map open after {label}");
    }

    private static ProbeResult ProbeMapScreen(RunState state, string context)
    {
        if (NMapScreen.Instance is { IsOpen: true } mapScreen)
        {
            if (mapScreen.IsTraveling)
                return new ProbeResult(ReadyKind.NotReady, "NMapScreen traveling");
            if (!ActiveScreenContext.Instance.IsCurrent(mapScreen))
                return new ProbeResult(ReadyKind.NotReady, "NMapScreen is not current top screen");
            if (!ReferenceEquals(MapScreenMapField.GetValue(mapScreen), state.Map))
                return new ProbeResult(ReadyKind.NotReady, "NMapScreen map does not match current act RunState.Map");
            if (!mapScreen.IsTravelEnabled)
                return new ProbeResult(ReadyKind.NotReady, "NMapScreen IsTravelEnabled=false");

            var dict = (Dictionary<MapCoord, NMapPoint>)MapScreenPointsDictField.GetValue(mapScreen)!;
            var travelable = RunSessionMap.Travelable(state).ToList();
            if (travelable.Count == 0)
                return new ProbeResult(ReadyKind.NotReady, "RunSessionMap.Travelable empty");
            foreach (var mp in travelable)
            {
                if (!dict.TryGetValue(mp.coord, out var node) || !node.IsNodeReady() || !node.IsEnabled)
                    return new ProbeResult(ReadyKind.NotReady, $"NMapPoint ({mp.coord.col},{mp.coord.row}) not ready/enabled");
            }

            return new ProbeResult(ReadyKind.Map, context);
        }
        return new ProbeResult(ReadyKind.NotReady, $"waiting for NMapScreen ({context})");
    }
}
