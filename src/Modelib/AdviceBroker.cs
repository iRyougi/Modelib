using System.Diagnostics;
using System.Text.Json;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Runs;
using Modelib.Adapters;
using Modelib.Protocol;

namespace Modelib;

/// <summary>
/// Advice requests (decisions D25-D29). A mod calls ModelibApi.RequestAdvice on the main thread; the frame for the
/// player's current decision is built read-only and queued; the model's advisor connection long-polls
/// <c>advice_wait</c>, gets the frame (header carries <c>request_id</c>), and answers with <c>advice</c>
/// (<c>choice</c> descriptor, <c>scores</c>, <c>note</c>, <c>values</c>, <c>candidate_values</c>, <c>meta</c>).
/// The answer (including the request's <c>decision</c> and <c>candidates</c> snapshot), or an error, reaches the mod's
/// callback on the main thread as JSON. Nothing is ever executed in the game. One advisor connection at a time.
/// </summary>
internal static class AdviceBroker
{
    private sealed class Request
    {
        public required string Id;
        public required byte[] Frame;
        public required JsonElement Decision;
        public required List<JsonElement> Candidates;
        public required Action<string> OnAnswer;
        public required long DeadlineMs;
    }

    private static readonly object Gate = new();
    private static readonly Queue<Request> Queued = new();
    private static readonly Dictionary<string, Request> Sent = new(StringComparer.Ordinal);
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static long _advisorConnId;
    private static IObservationEncoder? _advisorEncoder;
    private static bool _advisorVisibleState;
    private static int _nextId;

    public static bool AdvisorConnected { get { lock (Gate) return _advisorConnId != 0; } }

    public static void Register(long connId, IObservationEncoder encoder, bool visibleState)
    {
        lock (Gate)
        {
            if (_advisorConnId != 0 && _advisorConnId != connId)
                throw new NotSupportedException($"已有建议连接 #{_advisorConnId}；同一时刻只允许一个建议连接。");
            _advisorConnId = connId;
            _advisorEncoder = encoder;
            _advisorVisibleState = visibleState;
            Monitor.PulseAll(Gate);
            if (Awaiting.Count == 0 && LiveHooks.IsInstalled) return;
        }
        MainThreadDispatcher.EnqueueAsync(0, "advice-flush", () =>
        {
            LiveHooks.EnsureInstalled();
            FlushAwaitingOnMainThread();
            return Task.FromResult(true);
        }, isMutating: false);
    }

    public static void Unregister(long connId)
    {
        List<Request> dropped;
        lock (Gate)
        {
            if (_advisorConnId != connId) return;
            _advisorConnId = 0;
            _advisorEncoder = null;
            dropped = Queued.Concat(Sent.Values).ToList();
            Queued.Clear();
            Sent.Clear();
            Monitor.PulseAll(Gate);
        }
        foreach (var r in dropped) Deliver(r, Error(r.Id, "advisor_disconnected"));
    }

    /// <summary>Detaches the current advisor registration when ModelPackages switches the "advise" role to another model.</summary>
    public static void DetachAdvisorForSwitch()
    {
        List<Request> dropped;
        lock (Gate)
        {
            if (_advisorConnId == 0) return;
            _advisorConnId = 0;
            _advisorEncoder = null;
            dropped = Queued.Concat(Sent.Values).ToList();
            Queued.Clear();
            Sent.Clear();
            Monitor.PulseAll(Gate);
        }
        foreach (var r in dropped) Deliver(r, Error(r.Id, "advisor_switched"));
    }

    /// <summary>ModelibApi.RequestAdvice (main thread). Errors are delivered through the callback too, never thrown.</summary>
    public static void RequestOnMainThread(Action<string> onAnswer, int timeoutMs, string? modelId = null)
    {
        string id = "a" + Interlocked.Increment(ref _nextId);
        if (!RunManager.Instance.IsInProgress || RunManager.Instance.DebugOnlyGetState() is not { } runState)
        {
            Deliver(onAnswer, Error(id, "no_run"));
            return;
        }
        if (LiveRunController.ModelInControl && !LiveRunController.WaitingForPlayer)
        {
            Deliver(onAnswer, Error(id, "model_in_control"));
            return;
        }
        string? character = runState.Players.Count > 0 ? runState.Players[0].Character.Id.Entry : null;

        if (!string.IsNullOrWhiteSpace(modelId) && ModelPackages.RunningId("advise") != modelId)
        {
            if (LiveRunController.ModelInControl)
            {
                Deliver(onAnswer, Error(id, "model_in_control: 模型半托管期间不能切换建议模型"));
                return;
            }
            string? switchErr = ModelPackages.EnsureRole("advise", character, modelId);
            if (switchErr != null)
            {
                Deliver(onAnswer, Error(id, "no_advisor: " + switchErr));
                return;
            }
            lock (Gate) Awaiting.Add((id, onAnswer, Clock.ElapsedMilliseconds + Math.Max(100, timeoutMs) + AdvisorStartGraceMs));
            return;
        }

        IObservationEncoder? encoder;
        bool visibleState;
        lock (Gate) { encoder = _advisorEncoder; visibleState = _advisorVisibleState; }
        if (encoder == null)
        {
            // No advisor connected: start an enabled model package that advises for this character, and answer once it connects.
            string? why = ModelPackages.EnsureRole("advise", character);
            if (why != null)
            {
                Deliver(onAnswer, Error(id, "no_advisor: " + why));
                return;
            }
            lock (Gate) Awaiting.Add((id, onAnswer, Clock.ElapsedMilliseconds + Math.Max(100, timeoutMs) + AdvisorStartGraceMs));
            return;
        }
        try
        {
            BuildAndQueue(id, onAnswer, timeoutMs, encoder, visibleState);
        }
        catch (Exception ex)
        {
            // fail-open: RequestOnMainThread contract delivers errors through onAnswer rather than throwing to caller mod
            Log.Error($"[Modelib] RequestAdvice BuildAndQueue failed for {id}: {ex}");
            Deliver(onAnswer, Error(id, "internal_error: " + ex.GetBaseException().Message));
        }
    }

    /// <summary>Extra time an advice request may wait while the advisor's program starts (loading a network takes seconds).</summary>
    private const long AdvisorStartGraceMs = 60_000;

    private static readonly List<(string Id, Action<string> OnAnswer, long DeadlineMs)> Awaiting = new();

    /// <summary>Main thread, once an advisor has said hello: frames for the requests that waited for it.</summary>
    private static void FlushAwaitingOnMainThread()
    {
        List<(string Id, Action<string> OnAnswer, long DeadlineMs)> pending;
        IObservationEncoder? encoder;
        bool visibleState;
        lock (Gate)
        {
            pending = Awaiting.ToList();
            Awaiting.Clear();
            encoder = _advisorEncoder;
            visibleState = _advisorVisibleState;
        }
        foreach (var (id, onAnswer, deadline) in pending)
        {
            if (encoder == null) { Deliver(onAnswer, Error(id, "advisor_disconnected")); continue; }
            try
            {
                BuildAndQueue(id, onAnswer, (int)Math.Max(100, deadline - Clock.ElapsedMilliseconds), encoder, visibleState);
            }
            catch (Exception ex)
            {
                // fail-open: report this request's failure to its caller so remaining queued advice callbacks are not dropped
                Log.Error($"[Modelib] FlushAwaiting BuildAndQueue failed for {id}: {ex}");
                Deliver(onAnswer, Error(id, "internal_error: " + ex.GetBaseException().Message));
            }
        }
    }

    private static void BuildAndQueue(string id, Action<string> onAnswer, int timeoutMs, IObservationEncoder encoder, bool visibleState)
    {
        var (error, frame, decision, candidates) = LiveRunController.BuildAdviceFrame(encoder, visibleState, id);
        if (error != null)
        {
            Deliver(onAnswer, Error(id, error));
            return;
        }
        lock (Gate)
        {
            Queued.Enqueue(new Request
            {
                Id = id, Frame = frame!, Decision = decision, Candidates = candidates!, OnAnswer = onAnswer,
                DeadlineMs = Clock.ElapsedMilliseconds + Math.Max(100, timeoutMs),
            });
            Monitor.PulseAll(Gate);
        }
    }

    /// <summary>advice_wait (connection thread): the next queued request's frame, or {"timeout": true}.</summary>
    public static byte[] Wait(long connId, int timeoutMs)
    {
        long until = Clock.ElapsedMilliseconds + Math.Clamp(timeoutMs, 0, 600_000);
        lock (Gate)
        {
            while (true)
            {
                if (_advisorConnId != connId)
                    throw new InvalidOperationException("本连接不是当前的建议连接。");
                if (Queued.TryDequeue(out var r))
                {
                    Sent[r.Id] = r;
                    return r.Frame;
                }
                long left = until - Clock.ElapsedMilliseconds;
                if (left <= 0)
                    return ProtocolV1.JsonPayload(JsonSerializer.SerializeToUtf8Bytes(new { timeout = true }));
                Monitor.Wait(Gate, (int)Math.Min(left, int.MaxValue));
            }
        }
    }

    /// <summary>advice (connection thread): validates the answer against the request's candidates and hands it to the mod.</summary>
    public static byte[] Answer(long connId, JsonElement root)
    {
        string id = root.TryGetProperty("request_id", out var idProp) && idProp.ValueKind == JsonValueKind.String
            ? idProp.GetString()! : throw new ArgumentException("advice 缺少 request_id。");
        Request r;
        lock (Gate)
        {
            if (_advisorConnId != connId)
                throw new InvalidOperationException("本连接不是当前的建议连接。");
            if (!Sent.TryGetValue(id, out r!))
                throw new ArgumentException($"未知或已结束的 request_id：{id}（可能已超时）。");
        }

        var parsed = AdvicePayload.Parse(root, r.Candidates);

        lock (Gate)
        {
            if (!Sent.Remove(id))
                throw new ArgumentException($"request_id {id} 已超时。");
        }
        Deliver(r, JsonSerializer.Serialize(new
        {
            request_id = id,
            decision = r.Decision,
            candidates = r.Candidates,
            choice = parsed.Choice,
            choice_index = parsed.ChoiceIndex,
            scores = parsed.Scores,
            note = parsed.Note,
            values = parsed.Values,
            candidate_values = parsed.CandidateValues,
            meta = parsed.Meta,
        }));
        return ProtocolV1.JsonPayload(JsonSerializer.SerializeToUtf8Bytes(new { ok = true }));
    }

    /// <summary>Main-thread tick: requests past their deadline get {"error": "timeout"}.</summary>
    public static void ExpireOnMainThread()
    {
        List<Request>? expired = null;
        long now = Clock.ElapsedMilliseconds;
        List<(string Id, Action<string> OnAnswer, long DeadlineMs)>? lapsed = null;
        lock (Gate)
        {
            if (Awaiting.Count > 0)
            {
                lapsed = Awaiting.Where(a => a.DeadlineMs <= now).ToList();
                Awaiting.RemoveAll(a => a.DeadlineMs <= now);
            }
            foreach (var r in Queued.Concat(Sent.Values))
                if (r.DeadlineMs <= now) (expired ??= new()).Add(r);
        }
        if (lapsed != null)
            foreach (var a in lapsed) Deliver(a.OnAnswer, Error(a.Id, "timeout: advisor did not connect"));
        lock (Gate)
        {
            if (expired == null) return;
            var keep = Queued.Where(r => r.DeadlineMs > now).ToList();
            Queued.Clear();
            foreach (var r in keep) Queued.Enqueue(r);
            foreach (var r in expired) Sent.Remove(r.Id);
        }
        foreach (var r in expired) Deliver(r, Error(r.Id, "timeout"));
    }

    private static string Error(string id, string error) => JsonSerializer.Serialize(new { request_id = id, error });

    private static void Deliver(Request r, string json) => Deliver(r.OnAnswer, json);

    private static void Deliver(Action<string> onAnswer, string json)
    {
        MainThreadDispatcher.EnqueueAsync(0, "advice-answer", () =>
        {
            try { onAnswer(json); }
            catch (Exception ex) { Log.Error($"[Modelib] advice callback {onAnswer.Method.DeclaringType?.FullName} threw: {ex}"); }  // fail-open: another mod's callback must not break the bridge; logged with its type
            return Task.FromResult(true);
        }, isMutating: false);
    }
}
