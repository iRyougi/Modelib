using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Runs;
using Sts2Headless;

namespace Modelib;

/// <summary>
/// Installs the reference engine's standalone observation hooks (Observation.DrawTop.Install,
/// Observation.RawPreview.Install), read-only trackers for EventOption.Chosen, RunManager.OnEnded,
/// CardSelectCmd metadata (SelectInfo/Cancelable/NextMinSelect), PotionModel.OnUseWrapper (UsingPotion),
/// RelicCmd.Obtain completion tracking, EncodingWriteGuard, and loads frozen catalog/{vocab,aliases,no_downside_relics}.txt.
/// </summary>
internal static class LiveHooks
{
    private const BindingFlags NonPublicStatic = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Harmony HarmonyInstance = new("sts2.modelib");
    private static bool _installed;

    private static readonly ConditionalWeakTable<LocString, List<KeyValuePair<string, object>>> PreMergeOptionDescVars = new();
    private static readonly object ActionExceptionGate = new();
    private static readonly HashSet<GameAction> ObservedFaultedActions = new(ReferenceEqualityComparer.Instance);
    private static int _gameActionExceptionCount;
    private static string _firstGameActionException = string.Empty;
    private static string _gameActionExceptionRunId = string.Empty;
    private static Exception? _actionExecutorQueueFault;

    public static Task? PendingEventOptionTask { get; set; }
    public static Task? LastRelicObtainTask { get; set; }
    public static bool? LastRunVictory { get; set; }
    public static SelectInfo? ActiveCardSelectInfo { get; private set; }
    public static bool IsInstalled => _installed;

    public static int GameActionExceptionCount
    {
        get { lock (ActionExceptionGate) return _gameActionExceptionCount; }
    }

    public static string FirstGameActionException
    {
        get { lock (ActionExceptionGate) return _firstGameActionException; }
    }

    public static string GameActionExceptionRunId
    {
        get { lock (ActionExceptionGate) return _gameActionExceptionRunId; }
    }

    public static Exception? ActionExecutorQueueFault
    {
        get { lock (ActionExceptionGate) return _actionExecutorQueueFault; }
    }

    public static void ResetGameActionExceptions(string runId)
    {
        lock (ActionExceptionGate)
        {
            _gameActionExceptionCount = 0;
            _firstGameActionException = string.Empty;
            _gameActionExceptionRunId = runId ?? string.Empty;
            _actionExecutorQueueFault = null;
            ObservedFaultedActions.Clear();
        }
    }

    private static void RecordActionExecutorQueueFault(Exception ex)
    {
        lock (ActionExceptionGate)
        {
            _actionExecutorQueueFault ??= ex;
        }
        Log.Error($"[Modelib] Observed ActionExecutor queue-level fault: {ex.GetBaseException().GetType().Name}: {ex.GetBaseException().Message}");
    }

    public static void RecordGameActionExceptionIfAny(GameAction? action, Exception? explicitEx = null)
    {
        if (action == null) return;
        Exception? ex = explicitEx ?? action.Exception;
        if (ex == null) return;
        Exception baseEx = ex.GetBaseException();
        lock (ActionExceptionGate)
        {
            if (!ObservedFaultedActions.Add(action))
                return;
            _gameActionExceptionCount++;
            string summary = $"{action.GetType().Name}: {baseEx.GetType().Name}: {baseEx.Message}";
            if (string.IsNullOrEmpty(_firstGameActionException))
                _firstGameActionException = summary;
            Log.Warn($"[Modelib] Observed non-fatal GameAction exception #{_gameActionExceptionCount}: {summary}");
        }
    }

    public static bool TryGetPreMergeVariables(LocString loc, out List<KeyValuePair<string, object>>? vars) =>
        PreMergeOptionDescVars.TryGetValue(loc, out vars);

    public static void EnsureInstalled()
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("LiveHooks.EnsureInstalled 必须在主线程调用。");

        if (_installed)
            return;

        TryLoadCatalog();

        // 1. Reference engine standalone observation hooks (Sts2Headless/GameShim.cs:76-77)
        Observation.DrawTop.Install(HarmonyInstance);
        Observation.RawPreview.Install(HarmonyInstance);

        // 2. Read-only EventOption.Chosen task tracker (Sts2Headless/Engine/UiFlows.cs:16-20)
        var chosenMethod = AccessTools.Method(typeof(EventOption), nameof(EventOption.Chosen))
                           ?? throw new MissingMethodException(typeof(EventOption).FullName, nameof(EventOption.Chosen));
        HarmonyInstance.Patch(
            chosenMethod,
            postfix: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(AfterEventOptionChosen), NonPublicStatic)!));

        // 3. Read-only RunManager.OnEnded outcome tracker (postfix so outcome is recorded only after OnEnded succeeds)
        var onEndedMethod = AccessTools.Method(typeof(RunManager), nameof(RunManager.OnEnded))
                            ?? throw new MissingMethodException(typeof(RunManager).FullName, nameof(RunManager.OnEnded));
        HarmonyInstance.Patch(
            onEndedMethod,
            postfix: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(AfterRunEnded), NonPublicStatic)!));

        // 4. CardSelectCmd metadata capture (Sts2Headless/HeadlessFixes.cs:26-31, 57-68, 80-82 & GameShim.cs:62-63, 118-121)
        var setCancelablePrefix = new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(SetCardSelectCancelableAndInfo), NonPublicStatic)!);
        var afterCardSelectPostfix = new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(AfterCardSelectCmd), NonPublicStatic)!);
        var clearCancelableFinalizer = new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(ClearCardSelectCancelable), NonPublicStatic)!);
        foreach (var m in typeof(CardSelectCmd)
                     .GetMethods(BindingFlags.Public | BindingFlags.Static)
                     .Where(m => !m.ContainsGenericParameters && m.GetParameters().Any(p => p.ParameterType == typeof(CardSelectorPrefs))))
        {
            HarmonyInstance.Patch(m, prefix: setCancelablePrefix, postfix: afterCardSelectPostfix, finalizer: clearCancelableFinalizer);
        }

        var chooseACardMethod = AccessTools.Method(typeof(CardSelectCmd), nameof(CardSelectCmd.FromChooseACardScreen))
                                ?? throw new MissingMethodException(typeof(CardSelectCmd).FullName, nameof(CardSelectCmd.FromChooseACardScreen));
        HarmonyInstance.Patch(
            chooseACardMethod,
            prefix: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(BeforeChooseACardScreen), NonPublicStatic)!),
            postfix: afterCardSelectPostfix,
            finalizer: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(ClearChooseACardMinSelect), NonPublicStatic)!));

        var handUpgradeMethod = AccessTools.Method(typeof(CardSelectCmd), nameof(CardSelectCmd.FromHandForUpgrade));
        if (handUpgradeMethod != null)
        {
            HarmonyInstance.Patch(
                handUpgradeMethod,
                prefix: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(BeforeHandForUpgrade), NonPublicStatic)!),
                postfix: afterCardSelectPostfix,
                finalizer: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(ClearActiveCardSelectOnException), NonPublicStatic)!));
        }

        // 5. PotionModel.OnUseWrapper UsingPotion tracker (Sts2Headless/HeadlessFixes.cs:33-34, 70-78)
        var potionUseMethod = AccessTools.Method(typeof(PotionModel), nameof(PotionModel.OnUseWrapper))
                              ?? throw new MissingMethodException(typeof(PotionModel).FullName, nameof(PotionModel.OnUseWrapper));
        HarmonyInstance.Patch(
            potionUseMethod,
            prefix: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(BeforePotionUseWrapper), NonPublicStatic)!),
            postfix: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(AfterPotionUseWrapper), NonPublicStatic)!));

        // 6. Read-only NEventOptionButton._Ready pre-merge LocString snapshot (Obs/Events.cs:273-275)
        var optBtnReady = AccessTools.Method(typeof(NEventOptionButton), nameof(NEventOptionButton._Ready));
        if (optBtnReady != null)
        {
            HarmonyInstance.Patch(
                optBtnReady,
                prefix: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(BeforeEventOptionButtonReady), NonPublicStatic)!));
        }

        // 7. Read-only RelicCmd.Obtain task tracker (for TreasureRoom async relic obtain completion)
        var relicObtainMethod = AccessTools.Method(
            typeof(RelicCmd),
            nameof(RelicCmd.Obtain),
            new[] { typeof(RelicModel), typeof(MegaCrit.Sts2.Core.Entities.Players.Player), typeof(int) });
        if (relicObtainMethod != null)
        {
            HarmonyInstance.Patch(
                relicObtainMethod,
                postfix: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(AfterRelicObtain), NonPublicStatic)!));
        }

        // 8. Read-only GameAction.Execute fault observer (counts non-fatal ActionExecutor action exceptions per run)
        //    and ActionExecutor.ExecuteActions queue-level fault latch (propagated as run failure if whole queue faults)
        var gameActionExecuteMethod = AccessTools.Method(typeof(GameAction), nameof(GameAction.Execute));
        if (gameActionExecuteMethod != null)
        {
            HarmonyInstance.Patch(
                gameActionExecuteMethod,
                postfix: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(AfterGameActionExecute), NonPublicStatic)!));
        }

        var actionExecutorExecuteMethod = AccessTools.Method(typeof(ActionExecutor), "ExecuteActions");
        if (actionExecutorExecuteMethod != null)
        {
            HarmonyInstance.Patch(
                actionExecutorExecuteMethod,
                postfix: new HarmonyMethod(typeof(LiveHooks).GetMethod(nameof(AfterActionExecutorExecuteActions), NonPublicStatic)!));
        }

        // 9. Encoding-window write guard & read-only act-transition stage diagnostics
        EncodingWriteGuard.Install(HarmonyInstance);
        MainThreadDiagnostics.InstallReadOnlyStageHooks(HarmonyInstance);

        _installed = true;
        Log.Info($"[Modelib] LiveHooks initialized: vocabCount={Vocab.Count}, aliasesCount={Vocab.AliasIds.Count}, all observation & selector trackers active.");
    }

    public static void ResetRunTrackers()
    {
        PendingEventOptionTask = null;
        LastRelicObtainTask = null;
        LastRunVictory = null;
        ActiveCardSelectInfo = null;
        lock (ActionExceptionGate)
        {
            _actionExecutorQueueFault = null;
        }
        AgentCardSelector.ResetStaticTrackers();
        RewardsFlow.Reset();
        FakeScreens.Reset();
    }

    /// <summary>Whether the AlphaDefect catalog (vocab, aliases, no-downside relics) is loaded; see TryLoadCatalog.</summary>
    public static bool CatalogLoaded { get; private set; }

    /// <summary>Why the catalog is not loaded (null once loaded).</summary>
    public static string? CatalogProblem { get; private set; } = "catalog 尚未加载";

    /// <summary>
    /// Loads the AlphaDefect catalog once if it can be found (decision D23: optional). Without it the bridge still runs;
    /// only the alphadefect adapter and auto_relics, which need it, are refused. Main thread only.
    /// </summary>
    public static bool TryLoadCatalog(string? packageDir = null)
    {
        if (CatalogLoaded) return true;
        // Configured location first (environment, config file, default checkout), then a model package's own copy.
        string? catalogDir = ResolveCatalogDir() ?? (packageDir != null && Directory.Exists(packageDir) ? packageDir : null);
        if (catalogDir == null)
        {
            CatalogProblem = $"未找到 AlphaDefect catalog 目录（设置 MODELIB_AD_CATALOG_DIR，或在 {ModelibConfig.Path} 里写 catalog_dir）";
            return false;
        }
        string vocabPath = Path.Combine(catalogDir, "vocab.txt");
        if (!File.Exists(vocabPath) || !File.Exists(Path.Combine(catalogDir, "aliases.txt")))
        {
            CatalogProblem = $"catalog 目录缺 vocab.txt 或 aliases.txt：{catalogDir}";
            return false;
        }
        Vocab.Load(vocabPath);
        if (Vocab.Count <= 2)
            throw new InvalidOperationException($"词表加载异常（条数 {Vocab.Count}）：{vocabPath}");
        RewardsFlow.LoadNoDownside(Path.Combine(catalogDir, "no_downside_relics.txt"));
        CatalogLoaded = true;
        CatalogProblem = null;
        Log.Info($"[Modelib] AlphaDefect catalog: {catalogDir} (vocab {Vocab.Count}).");
        return true;
    }

    private static string? ResolveCatalogDir()
    {
        string? envDir = ModelibConfig.Get("MODELIB_AD_CATALOG_DIR", "catalog_dir");
        if (!string.IsNullOrWhiteSpace(envDir) && Directory.Exists(envDir))
            return Path.GetFullPath(envDir);

        // Shipped with the mod (mods/Modelib/catalog/), redistributed with the AlphaDefect author's permission.
        string? modDir = Path.GetDirectoryName(typeof(LiveHooks).Assembly.Location);
        if (!string.IsNullOrEmpty(modDir) && File.Exists(Path.Combine(modDir, "catalog", "vocab.txt")))
            return Path.Combine(modDir, "catalog");

        string home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            string fallback = Path.Combine(home, "workspace", "sts2-ai-artifacts", "alphadefect-public", "game-v0.114.0", "engine", "catalog");
            if (Directory.Exists(fallback))
                return fallback;
        }

        return null;
    }

    private static void AfterEventOptionChosen(Task __result) => PendingEventOptionTask = __result;

    private static void BeforeEventOptionButtonReady(NEventOptionButton __instance)
    {
        var desc = __instance.Option?.Description;
        if (desc != null && !PreMergeOptionDescVars.TryGetValue(desc, out _))
        {
            PreMergeOptionDescVars.Add(desc, desc.Variables.ToList());
        }
    }

    private static void AfterRelicObtain(Task __result) => LastRelicObtainTask = __result;

    private static void AfterGameActionExecute(GameAction __instance, Task __result)
    {
        if (__result == null || !RunManager.Instance.IsInProgress) return;
        if (__result.IsCompleted)
        {
            if (__result.IsFaulted || __instance.Exception != null)
                RecordGameActionExceptionIfAny(__instance, __result.Exception);
            return;
        }
        _ = __result.ContinueWith(
            t =>
            {
                if (!RunManager.Instance.IsInProgress) return;
                if (t.IsFaulted || __instance.Exception != null)
                    RecordGameActionExceptionIfAny(__instance, t.Exception);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void AfterActionExecutorExecuteActions(Task __result)
    {
        if (__result == null || !RunManager.Instance.IsInProgress) return;
        if (__result.IsCompleted)
        {
            if (__result.IsFaulted && __result.Exception != null)
                RecordActionExecutorQueueFault(__result.Exception);
            else if (__result.IsCanceled)
                RecordActionExecutorQueueFault(new OperationCanceledException("ActionExecutor.ExecuteActions was canceled."));
            return;
        }
        _ = __result.ContinueWith(
            t =>
            {
                if (!RunManager.Instance.IsInProgress) return;
                if (t.IsFaulted && t.Exception != null)
                    RecordActionExecutorQueueFault(t.Exception);
                else if (t.IsCanceled)
                    RecordActionExecutorQueueFault(new OperationCanceledException("ActionExecutor.ExecuteActions was canceled."));
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void AfterRunEnded(bool isVictory) => LastRunVictory = isVictory;

    // Corresponds to Sts2Headless/HeadlessFixes.cs:57-68
    private static void SetCardSelectCancelableAndInfo(object[] __args, MethodBase __originalMethod)
    {
        CardSelectorPrefs prefs = __args.FirstOrDefault(a => a is CardSelectorPrefs) is CardSelectorPrefs pr ? pr : default;
        AgentCardSelector.NextCancelable = prefs.Cancelable;
        var ps = __originalMethod.GetParameters();
        int si = Array.FindIndex(ps, q => q.Name == "source");
        var info = new SelectInfo(
            prefs.Prompt?.LocTable,
            prefs.Prompt?.LocEntryKey,
            __originalMethod.Name,
            __args.OfType<EnchantmentModel>().FirstOrDefault(),
            si >= 0 && si < __args.Length ? __args[si] as AbstractModel : null);
        AgentCardSelector.NextInfo = info;
        ActiveCardSelectInfo = info;
    }

    private static Exception? ClearCardSelectCancelable(Exception? __exception)
    {
        AgentCardSelector.NextCancelable = false;
        AgentCardSelector.NextInfo = null;
        if (__exception != null)
            ActiveCardSelectInfo = null;
        return __exception;
    }

    // Corresponds to Sts2Headless/GameShim.cs:118-122 & HeadlessFixes.cs:82
    private static void BeforeChooseACardScreen(bool canSkip)
    {
        AgentCardSelector.NextMinSelect = canSkip ? 0 : 1;
        var info = new SelectInfo(null, null, "FromChooseACardScreen", null);
        AgentCardSelector.NextInfo = info;
        ActiveCardSelectInfo = info;
    }

    private static Exception? ClearChooseACardMinSelect(Exception? __exception)
    {
        AgentCardSelector.NextMinSelect = null;
        AgentCardSelector.NextInfo = null;
        if (__exception != null)
            ActiveCardSelectInfo = null;
        return __exception;
    }

    private static void BeforeHandForUpgrade(AbstractModel? source)
    {
        ActiveCardSelectInfo = new SelectInfo(
            "gameplay_ui",
            "CHOOSE_CARD_UPGRADE_HEADER",
            nameof(CardSelectCmd.FromHandForUpgrade),
            null,
            source);
    }

    private static Exception? ClearActiveCardSelectOnException(Exception? __exception)
    {
        if (__exception != null)
            ActiveCardSelectInfo = null;
        return __exception;
    }

    private static void AfterCardSelectCmd(Task? __result)
    {
        var captured = ActiveCardSelectInfo;
        if (captured == null)
            return;
        if (__result == null || __result.IsCompleted)
        {
            if (ReferenceEquals(ActiveCardSelectInfo, captured))
                ActiveCardSelectInfo = null;
            return;
        }
        _ = ClearActiveCardSelectWhenDoneAsync(captured, __result);
    }

    private static async Task ClearActiveCardSelectWhenDoneAsync(SelectInfo captured, Task t)
    {
        try
        {
            await t;
        }
        catch (Exception)
        {
            // fail-open: task fault/cancellation belongs to the game caller awaiting CardSelectCmd; tracker only clears ActiveCardSelectInfo
        }
        finally
        {
            if (ReferenceEquals(ActiveCardSelectInfo, captured))
                ActiveCardSelectInfo = null;
        }
    }

    // Corresponds to Sts2Headless/HeadlessFixes.cs:70-78
    private static void BeforePotionUseWrapper(PotionModel __instance) =>
        AgentCardSelector.UsingPotion = __instance;

    private static void AfterPotionUseWrapper(PotionModel __instance, ref Task __result) =>
        __result = ClearUsingPotionWhenDoneAsync(__instance, __result);

    private static async Task ClearUsingPotionWhenDoneAsync(PotionModel p, Task t)
    {
        try
        {
            await t;
        }
        finally
        {
            if (ReferenceEquals(AgentCardSelector.UsingPotion, p))
                AgentCardSelector.UsingPotion = null;
        }
    }
}
