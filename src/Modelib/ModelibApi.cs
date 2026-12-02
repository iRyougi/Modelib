using Godot;
using MegaCrit.Sts2.Core.Logging;

namespace Modelib;

/// <summary>Who controls the run right now.</summary>
public enum ModelibControl
{
    /// <summary>No model has said hello on the bridge.</summary>
    Waiting,
    /// <summary>A model is connected; the player has control (no run attached, or control was released).</summary>
    Player,
    /// <summary>A model controls a run (after reset or attach).</summary>
    Model,
}

/// <summary>
/// Public C# API for other mods built on top of Modelib (status lines, control panels, settings screens).
/// Declare the dependency in your mod manifest (<c>"dependencies": [{"id": "Modelib", "min_version": "0.4.0"}]</c>)
/// and reference Modelib.dll without copying it. Preview: until 1.0 members may still change between minor versions;
/// from 1.0 on they are only ever added within a major <see cref="Version"/>.
/// Call everything on the Godot main thread. Modelib itself adds no UI; status lines, hotkeys and panels belong in such mods.
/// </summary>
public static class ModelibApi
{
    /// <summary>Version of this C# API (semantic versioning; separate from the wire protocol).</summary>
    public const string Version = "0.4.0";

    /// <summary>Wire protocol spoken to external models, e.g. "modelib/1".</summary>
    public static string Protocol => global::Modelib.Protocol.ProtocolV1.Name;

    /// <summary>"isolated" (copy started by the launch scripts) or "client" (the player's own game, e.g. from Steam).</summary>
    public static string Mode => ModelibMode.Name;

    /// <summary>Loopback TCP port models connect to.</summary>
    public static int Port => BridgeServer.Port;

    /// <summary>Whether the AlphaDefect catalog is loaded (needed by the alphadefect adapter and auto_relics).</summary>
    public static bool CatalogLoaded => LiveHooks.CatalogLoaded;

    /// <summary>Current controller of the run.</summary>
    public static ModelibControl Control =>
        LiveRunController.ModelInControl ? ModelibControl.Model
        : BridgeServer.HelloConnections > 0 ? ModelibControl.Player
        : ModelibControl.Waiting;

    /// <summary>Raised on the main thread, at most once per frame, when <see cref="Control"/> changes.</summary>
    public static event Action<ModelibControl>? ControlChanged;

    /// <summary>
    /// The decision the model has been given and not answered yet, as the frame-header JSON it received
    /// (decision, candidate descriptors, and visible_state if the model asked for it); null when there is none.
    /// </summary>
    public static string? CurrentDecisionJson => LiveRunController.CurrentHeaderJson;

    /// <summary>True while the model waits for the player to handle a decision outside its scope ("kinds").</summary>
    public static bool WaitingForPlayer => LiveRunController.WaitingForPlayer;

    /// <summary>Raised on the main thread when a decision frame is handed to the model (argument: frame-header JSON).</summary>
    public static event Action<string>? DecisionReady;

    /// <summary>Raised on the main thread right after the model's choice is carried out (argument: the chosen candidate descriptor JSON).</summary>
    public static event Action<string>? DecisionTaken;

    /// <summary>Whether a model is connected with the "advise" capability.</summary>
    public static bool AdvisorConnected => AdviceBroker.AdvisorConnected;

    /// <summary>
    /// Read-only snapshot of the player's current decision (same header JSON shape as a decision frame: <c>decision</c>,
    /// <c>candidates</c>, and <c>state</c> when <paramref name="includeVisibleState"/> is true). Returns null when no
    /// run is active, the model is in control, or the screen is between decisions.
    /// </summary>
    public static string? SnapshotPlayerDecisionJson(bool includeVisibleState = true) =>
        LiveRunController.SnapshotPlayerDecisionJson(includeVisibleState);

    /// <summary>
    /// Asks the connected advisor model about the decision in front of the player, without doing anything in the game.
    /// <paramref name="onAnswer"/> runs on the main thread with JSON:
    /// <c>{"request_id", "decision", "candidates", "choice": descriptor|null, "choice_index": n|null,
    /// "scores": [..]|null, "note": text|null, "values": {name: number}|null, "candidate_values": [..]|null,
    /// "meta": object|null}</c> (values: the model's estimates; "run_win" and "fight_win" are win probabilities 0-1),
    /// or <c>{"request_id", "error": "..."}</c> (no_advisor, model_in_control, not_ready, unsupported, timeout, advisor_disconnected, ...).
    /// Supported decisions: Combat, CardSelect, Map, CardReward, Rewards, Event, RestSite, Shop (including FakeMerchant), Treasure.
    /// </summary>
    public static void RequestAdvice(Action<string> onAnswer, int timeoutMs = 10_000) =>
        AdviceBroker.RequestOnMainThread(onAnswer, timeoutMs);

    /// <summary>
    /// Same as <see cref="RequestAdvice(Action{string}, int)"/>, optionally targeting a specific advisor model id.
    /// Role-isolated: never stops a different model currently playing the run.
    /// </summary>
    public static void RequestAdvice(Action<string> onAnswer, int timeoutMs, string? modelId) =>
        AdviceBroker.RequestOnMainThread(onAnswer, timeoutMs, modelId);

    /// <summary>Model packages discovered from user weight packs (%APPDATA%/Modelib/models) and loaded mods.</summary>
    public static IReadOnlyList<ModelibModelInfo> Models => ModelPackages.List();

    /// <summary>Shared runtimes discovered among loaded mods.</summary>
    public static IReadOnlyList<ModelibRuntimeInfo> Runtimes => ModelPackages.ListRuntimes();

    /// <summary>Problems encountered while loading or starting model packages and runtimes.</summary>
    public static IReadOnlyList<string> ModelProblems => ModelPackages.LoadProblems;

    /// <summary>Problems encountered while loading observation adapter plugins.</summary>
    public static IReadOnlyList<string> AdapterProblems => Adapters.AdapterRegistry.LoadProblems;

    /// <summary>Current unrecoverable or sticky bridge fault, or null when healthy.</summary>
    public static string? BridgeFault => BridgeServer.CombinedStickyFault;

    /// <summary>Re-scans user weight packs and loaded mods without restarting the game.</summary>
    public static void ReloadModels() => ModelPackages.Reload();

    /// <summary>Sets (or clears with null) the preferred model package id for a role ("play" or "advise") in this session.</summary>
    public static void SetPreferredModel(string role, string? modelId) => ModelPackages.SetPreferred(role, modelId);

    /// <summary>Returns the preferred model package id set via <see cref="SetPreferredModel"/> for a role ("play" or "advise"), or null.</summary>
    public static string? GetPreferredModel(string role) => ModelPackages.GetPreferred(role);

    /// <summary>
    /// If <paramref name="model"/> requires a shared runtime that is NOT currently installed, returns its Steam Workshop
    /// item id (when known, digits only) so a UI mod can open <c>steam://url/CommunityFilePage/&lt;id&gt;</c>; else null.
    /// </summary>
    public static string? MissingRuntimeWorkshopId(ModelibModelInfo model)
    {
        if (string.IsNullOrWhiteSpace(model.Runtime)) return null;
        if (Runtimes.Any(r => string.Equals(r.Id, model.Runtime, StringComparison.Ordinal))) return null;
        return model.RuntimeWorkshopId;
    }

    /// <summary>
    /// Synchronously imports a pure-weight <c>.modelpack</c> / <c>.zip</c> archive into <c>%APPDATA%/Modelib/models</c>
    /// and hot-reloads <see cref="Models"/>. Executable files and <c>command</c> manifests are refused.
    /// </summary>
    public static (bool Ok, string? Id, string? Error) ImportModelPack(string archivePath) =>
        ModelPackages.ImportPack(archivePath);

    /// <summary>
    /// Non-blocking version of <see cref="ImportModelPack"/>: extracts and validates the archive on a background thread,
    /// then swaps the folder, reloads <see cref="Models"/>, and invokes <paramref name="onComplete"/> on the main thread.
    /// </summary>
    public static void ImportModelPackAsync(string archivePath, Action<bool, string?, string?> onComplete) =>
        ModelPackages.ImportPackAsync(archivePath, onComplete);

    /// <summary>Raised on the main thread after <see cref="ReloadModels"/> or model-pack import updates the model list.</summary>
    public static event Action? ModelsChanged;

    /// <summary>
    /// Asks the model to play the run in progress (or the next run, if none is in progress): starts an enabled model
    /// package that plays this character if none runs, and its runner takes over. Returns null on success, else why not.
    /// Installing a model package never makes it play by itself; this (or the config file's "model") does.
    /// </summary>
    public static string? RequestPlay() => ModelPackages.RequestPlay();

    /// <summary>
    /// Same as <see cref="RequestPlay()"/>, with optional <see cref="ModelibPlayOptions"/> (specific model id,
    /// partial-control decision <c>Kinds</c>, <c>AutoGold</c>, <c>AutoRelics</c>).
    /// </summary>
    public static string? RequestPlay(ModelibPlayOptions? options) => ModelPackages.RequestPlay(options);

    /// <summary>Withdraws the play request and gives control back to the player now; the run is left as it is.</summary>
    public static void CancelPlay() => ModelPackages.CancelPlay();

    /// <summary>Whether the model is asked to play the run in progress.</summary>
    public static bool PlayRequested => ModelPackages.PlayRequested;

    /// <summary>Id of the running package for a role ("play" or "advise"), or null.</summary>
    public static string? RunningModel(string role) => ModelPackages.RunningId(role);

    /// <summary>Starts a model package, replacing the running one of the same role. Returns null on success, else why not.</summary>
    public static string? StartModel(string id) => ModelPackages.Start(id);

    /// <summary>Stops a running model package.</summary>
    public static void StopModel(string id) => ModelPackages.Stop(id);

    /// <summary>Raised on the main thread when a model package's program exits (arguments: package id, exit code).</summary>
    public static event Action<string, int>? ModelExited;

    /// <summary>
    /// Raised on the main thread when the decision in front of the player changes while the player has control
    /// (argument: decision kind, e.g. "Combat", or "" when there is none). Only polled while someone subscribes.
    /// </summary>
    public static event Action<string>? PlayerDecisionChanged;

    /// <summary>
    /// Gives control back to the player now, leaving the run exactly as it is (same as the protocol's release).
    /// The model can take control again with attach. Returns false if no model was in control.
    /// </summary>
    public static bool Release()
    {
        if (!LiveRunController.ModelInControl) return false;
        MainThreadDispatcher.EnqueueAsync(0, "api-release", () =>
        {
            LiveRunController.ReleaseOnMainThread();
            return Task.FromResult(true);
        });
        return true;
    }

    private static ModelibControl _last = ModelibControl.Waiting;

    internal static void Install()
    {
        if (Engine.GetMainLoop() is SceneTree tree)
            tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(OnProcessFrame));
    }

    private static int _tick;
    private static int _modelTick;
    private static bool _modelFailLogged;
    private static string _lastPlayerDecision = "";
    private static bool _peekFailedLogged;

    private static void OnProcessFrame()
    {
        AdviceBroker.ExpireOnMainThread();
        RaiseIfChanged();
        if (++_modelTick % 30 == 0)
        {
            try { ModelPackages.TickOnMainThread(); }
            catch (Exception ex) { if (!_modelFailLogged) Log.Error($"[Modelib] model package selection failed: {ex}"); _modelFailLogged = true; }  // fail-open: logged once; the bridge itself keeps running
        }
        if (PlayerDecisionChanged != null && ++_tick % 10 == 0) PollPlayerDecision();
    }

    private static void PollPlayerDecision()
    {
        string kind = "";
        if (Control != ModelibControl.Model || WaitingForPlayer)
        {
            try { kind = LiveRunController.PeekPlayerDecisionKind() ?? ""; }
            catch (Exception ex)
            {
                if (!_peekFailedLogged) Log.Error($"[Modelib] reading the player's decision failed: {ex}");  // fail-open: reported as "no decision"; logged once
                _peekFailedLogged = true;
            }
        }
        if (kind == _lastPlayerDecision) return;
        _lastPlayerDecision = kind;
        Notify(PlayerDecisionChanged, kind, nameof(PlayerDecisionChanged));
    }

    private static void RaiseIfChanged()
    {
        var now = Control;
        if (now == _last) return;
        _last = now;
        Log.Info($"[Modelib] control: {now}");
        Notify(ControlChanged, now, nameof(ControlChanged));
    }

    internal static void RaiseModelsChanged()
    {
        if (ModelsChanged == null) return;
        foreach (Action h in ModelsChanged.GetInvocationList())
        {
            try { h(); }
            catch (Exception ex) { Log.Error($"[Modelib] ModelsChanged subscriber {h.Method.DeclaringType?.FullName} threw: {ex}"); }  // fail-open: another mod's handler must not break reload; logged
        }
    }

    internal static void RaiseModelExited(string id, int code)
    {
        if (ModelExited == null) return;
        foreach (Action<string, int> h in ModelExited.GetInvocationList())
        {
            try { h(id, code); }
            catch (Exception ex) { Log.Error($"[Modelib] ModelExited subscriber {h.Method.DeclaringType?.FullName} threw: {ex}"); }  // fail-open: another mod's handler must not break the bridge; logged
        }
    }

    internal static void RaiseDecisionReady(string headerJson) => Notify(DecisionReady, headerJson, nameof(DecisionReady));

    internal static void RaiseDecisionTaken(string descriptorJson) => Notify(DecisionTaken, descriptorJson, nameof(DecisionTaken));

    private static void Notify<T>(Action<T>? handlers, T arg, string name)
    {
        if (handlers == null) return;
        foreach (Action<T> h in handlers.GetInvocationList())
        {
            try { h(arg); }
            catch (Exception ex) { Log.Error($"[Modelib] {name} subscriber {h.Method.DeclaringType?.FullName} threw: {ex}"); }  // fail-open: another mod's handler must not break the model's frame; logged with the subscriber's type
        }
    }
}
