using System.Reflection;
using HarmonyLib;
using Godot;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;

namespace Modelib;

/// <summary>
/// Lock-free main-thread state snapshot and read-only act-transition stage logger.
/// Updated on the Godot main thread during ProcessFrame and operation checkpoints so that
/// any worker thread hitting a step timeout can immediately log and return the exact main-thread
/// state (top screen, active operation, wait condition, queue depth, frame heartbeat age, and act-transition stage)
/// even when the Godot main thread itself is blocked.
/// </summary>
internal static class MainThreadDiagnostics
{
    private static readonly FieldInfo? OverlayListField =
        AccessTools.Field(typeof(NOverlayStack), "_overlays");

    private static readonly FieldInfo? RewardsProceedBtnField =
        AccessTools.Field(typeof(NRewardsScreen), "_proceedButton");

    private static readonly FieldInfo? RewardsIsTerminalField =
        AccessTools.Field(typeof(NRewardsScreen), "_isTerminal");

    private static long _frameCount;
    private static long _lastFrameTickMs = System.Environment.TickCount64;
    private static volatile string _topScreenType = "<uninitialized>";
    private static volatile string _activeOperation = "<idle>";
    private static volatile string _waitCondition = "<none>";
    private static volatile string _overlaySummary = "<none>";
    private static volatile string _runStateSummary = "<none>";
    private static volatile string _actTransitionStage = "<none>";

    public static void AttachProcessFrameHeartbeat()
    {
        RefreshFromMainThread();
        if (Engine.GetMainLoop() is SceneTree tree)
        {
            tree.Connect(
                SceneTree.SignalName.ProcessFrame,
                Callable.From(OnProcessFrame));
        }
    }

    public static void SetActiveOperation(string opName)
    {
        _activeOperation = opName;
        if (MegaCrit.Sts2.Core.Nodes.NGame.IsMainThread())
            RefreshFromMainThread();
    }

    public static void ClearActiveOperation(string opName)
    {
        if (string.Equals(_activeOperation, opName, StringComparison.Ordinal))
        {
            _activeOperation = "<idle>";
            _waitCondition = "<none>";
        }
    }

    public static void SetWaitCondition(string condition)
    {
        _waitCondition = condition;
        if (MegaCrit.Sts2.Core.Nodes.NGame.IsMainThread())
            RefreshFromMainThread();
    }

    public static void RecordActStage(string stage)
    {
        _actTransitionStage = $"{stage}@{DateTime.Now:HH:mm:ss.fff}";
        Log.Info($"[Modelib.Diag] ActTransition: {stage}");
    }

    private static void OnProcessFrame()
    {
        Interlocked.Increment(ref _frameCount);
        Volatile.Write(ref _lastFrameTickMs, System.Environment.TickCount64);
        RefreshFromMainThread();
    }

    public static void RefreshFromMainThread()
    {
        try
        {
            var top = ActiveScreenContext.Instance?.GetCurrentScreen();
            _topScreenType = top?.GetType().FullName ?? "<null>";

            if (NOverlayStack.Instance is { ScreenCount: > 0 } stack && OverlayListField?.GetValue(stack) is System.Collections.IList list && list.Count > 0)
            {
                var topOv = list[list.Count - 1];
                string ovDesc = $"{topOv?.GetType().Name}(count={list.Count})";
                if (topOv is NRewardsScreen rws)
                {
                    var btn = RewardsProceedBtnField?.GetValue(rws) as NProceedButton;
                    bool? isTerm = RewardsIsTerminalField?.GetValue(rws) as bool?;
                    ovDesc += $"[complete={rws.IsComplete},term={isTerm},proceedEnabled={btn?.IsEnabled},isSkip={btn?.IsSkip}]";
                }
                _overlaySummary = ovDesc;
            }
            else
            {
                _overlaySummary = "<empty>";
            }

            var rm = RunManager.Instance;
            var state = rm?.DebugOnlyGetState();
            if (state != null && rm != null)
            {
                var map = NMapScreen.Instance;
                _runStateSummary =
                    $"act={state.CurrentActIndex + 1},actFloor={state.ActFloor},totalFloor={state.TotalFloor}," +
                    $"room={state.CurrentRoom?.GetType().Name ?? "<null>"}," +
                    $"changingRooms={rm.IsChangingRooms}," +
                    $"qRunning={rm.ActionExecutor.IsRunning},qEmpty={rm.ActionQueueSet.IsEmpty}," +
                    $"combat={CombatManager.Instance.IsInProgress}," +
                    $"mapOpen={map?.IsOpen},mapTravel={map?.IsTravelEnabled},mapTraveling={map?.IsTraveling}";
            }
            else
            {
                _runStateSummary = "state=null";
            }
        }
        catch (Exception ex)
        {
            _runStateSummary = $"snapshotErr={ex.GetType().Name}:{ex.Message}";
        }
    }

    public static string FormatSnapshot()
    {
        long ageMs = Math.Max(0, System.Environment.TickCount64 - Volatile.Read(ref _lastFrameTickMs));
        long frames = Interlocked.Read(ref _frameCount);
        int queued = MainThreadDispatcher.QueuedCount;
        string running = MainThreadDispatcher.FormatRunningHandles();
        return $"top_screen={_topScreenType} | active_op={_activeOperation} | wait_condition={_waitCondition} | " +
               $"queue_pending={queued} | running_ops=[{running}] | frame_age_ms={ageMs} (frames={frames}) | " +
               $"overlay={_overlaySummary} | run={_runStateSummary} | act_stage={_actTransitionStage}";
    }

    public static void InstallReadOnlyStageHooks(Harmony harmony)
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Static;

        if (AccessTools.Method(typeof(NRewardsScreen), "OnProceedButtonPressed") is { } rwProceed)
        {
            harmony.Patch(rwProceed, prefix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnRewardsProceedPrefix), flags)!));
        }
        if (AccessTools.Method(typeof(ActChangeSynchronizer), nameof(ActChangeSynchronizer.SetLocalPlayerReady)) is { } setReady)
        {
            harmony.Patch(setReady, prefix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnActSetReadyPrefix), flags)!));
        }
        if (AccessTools.Method(typeof(ActChangeSynchronizer), "MoveToNextAct") is { } moveNextAct)
        {
            harmony.Patch(moveNextAct, prefix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnMoveToNextActPrefix), flags)!));
        }
        if (AccessTools.Method(typeof(RunManager), nameof(RunManager.EnterNextAct)) is { } enterNextAct)
        {
            harmony.Patch(
                enterNextAct,
                prefix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnEnterNextActPrefix), flags)!),
                postfix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnEnterNextActPostfix), flags)!));
        }
        if (AccessTools.Method(typeof(RunManager), nameof(RunManager.EnterAct)) is { } enterAct)
        {
            harmony.Patch(
                enterAct,
                prefix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnEnterActPrefix), flags)!),
                postfix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnEnterActPostfix), flags)!));
        }
        if (AccessTools.Method(typeof(RunManager), nameof(RunManager.SetActInternal)) is { } setActInternal)
        {
            harmony.Patch(
                setActInternal,
                prefix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnSetActInternalPrefix), flags)!),
                postfix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnSetActInternalPostfix), flags)!));
        }
        if (AccessTools.Method(typeof(PreloadManager), nameof(PreloadManager.LoadActAssets)) is { } loadActAssets)
        {
            harmony.Patch(
                loadActAssets,
                prefix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnLoadActAssetsPrefix), flags)!),
                postfix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnLoadActAssetsPostfix), flags)!));
        }
        if (AccessTools.Method(typeof(RunManager), "GenerateMap") is { } genMap)
        {
            harmony.Patch(
                genMap,
                prefix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnGenerateMapPrefix), flags)!),
                postfix: new HarmonyMethod(typeof(MainThreadDiagnostics).GetMethod(nameof(OnGenerateMapPostfix), flags)!));
        }
    }

    private static void ObserveTask(string name, Task? task)
    {
        if (task == null) return;
        if (task.IsCompleted)
        {
            RecordActStage($"{name}:done_sync(status={task.Status})");
            return;
        }
        _ = task.ContinueWith(
            t =>
            {
                if (t.IsFaulted)
                    RecordActStage($"{name}:FAULTED({t.Exception?.GetBaseException().GetType().Name}:{t.Exception?.GetBaseException().Message})");
                else if (t.IsCanceled)
                    RecordActStage($"{name}:CANCELED");
                else
                    RecordActStage($"{name}:completed");
            },
            TaskScheduler.Default);
    }

    private static void OnRewardsProceedPrefix(NRewardsScreen __instance)
    {
        var btn = RewardsProceedBtnField?.GetValue(__instance) as NProceedButton;
        bool? isTerm = RewardsIsTerminalField?.GetValue(__instance) as bool?;
        var st = RunManager.Instance.DebugOnlyGetState();
        RecordActStage($"NRewardsScreen.OnProceedButtonPressed(term={isTerm},complete={__instance.IsComplete},btnEnabled={btn?.IsEnabled},isSkip={btn?.IsSkip},act={st?.CurrentActIndex},floor={st?.TotalFloor},room={st?.CurrentRoom?.RoomType})");
    }

    private static void OnActSetReadyPrefix() => RecordActStage("ActChangeSynchronizer.SetLocalPlayerReady");
    private static void OnMoveToNextActPrefix() => RecordActStage("ActChangeSynchronizer.MoveToNextAct");
    private static void OnEnterNextActPrefix() => RecordActStage("RunManager.EnterNextAct:begin");
    private static void OnEnterNextActPostfix(Task __result) => ObserveTask("RunManager.EnterNextAct", __result);
    private static void OnEnterActPrefix(int currentActIndex) => RecordActStage($"RunManager.EnterAct({currentActIndex}):begin");
    private static void OnEnterActPostfix(int currentActIndex, Task __result) => ObserveTask($"RunManager.EnterAct({currentActIndex})", __result);
    private static void OnSetActInternalPrefix(int actIndex) => RecordActStage($"RunManager.SetActInternal({actIndex}):begin");
    private static void OnSetActInternalPostfix(int actIndex, Task __result) => ObserveTask($"RunManager.SetActInternal({actIndex})", __result);
    private static void OnLoadActAssetsPrefix() => RecordActStage("PreloadManager.LoadActAssets:begin");
    private static void OnLoadActAssetsPostfix(Task __result) => ObserveTask("PreloadManager.LoadActAssets", __result);
    private static void OnGenerateMapPrefix() => RecordActStage("RunManager.GenerateMap:begin");
    private static void OnGenerateMapPostfix(Task __result) => ObserveTask("RunManager.GenerateMap", __result);
}
