using System.Diagnostics;
using System.Text;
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
/// The answer (including the request's <c>decision</c> and <c>candidates</c> snapshot so scores/candidate_values align
/// unambiguously), or an error, reaches the mod's callback on the main thread as JSON. Nothing is ever executed in the
/// game. One advisor connection at a time.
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
            if (Awaiting.Count == 0) return;
        }
        MainThreadDispatcher.EnqueueAsync(0, "advice-flush", () =>
        {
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

    /// <summary>ModelibApi.RequestAdvice (main thread). Errors are delivered through the callback too, never thrown.</summary>
    public static void RequestOnMainThread(Action<string> onAnswer, int timeoutMs, string? modelId = null)
    {
        string id = "a" + Interlocked.Increment(ref _nextId);
        string? character = RunManager.Instance.IsInProgress && RunManager.Instance.DebugOnlyGetState() is { Players.Count: > 0 } s
            ? s.Players[0].Character.Id.Entry : null;

        if (!string.IsNullOrWhiteSpace(modelId) && ModelPackages.RunningId("advise") != modelId)
        {
            string? startErr = ModelPackages.Start(modelId, character);
            if (startErr != null)
            {
                Deliver(onAnswer, Error(id, "no_advisor: " + startErr));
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
            // No advisor connected: start an enabled model package that advises, and answer once it has connected.
            string? why = ModelPackages.EnsureRole("advise", character);
            if (why != null)
            {
                Deliver(onAnswer, Error(id, "no_advisor: " + why));
                return;
            }
            lock (Gate) Awaiting.Add((id, onAnswer, Clock.ElapsedMilliseconds + Math.Max(100, timeoutMs) + AdvisorStartGraceMs));
            return;
        }
        BuildAndQueue(id, onAnswer, timeoutMs, encoder, visibleState);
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
            BuildAndQueue(id, onAnswer, (int)Math.Max(100, deadline - Clock.ElapsedMilliseconds), encoder, visibleState);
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

    public const int MaxValues = 16;
    public const int MaxMetaBytes = 65_536;

    /// <summary>
    /// Optional <c>values</c>: the model's own estimates for the position, as an object of up to 16 finite numbers keyed
    /// by short names. Reserved names: <c>run_win</c> and <c>fight_win</c> (probabilities 0-1 of winning the run / the
    /// current fight); anything else is model-defined (e.g. a raw value-head output).
    /// </summary>
    private static Dictionary<string, double>? ParseValuesObject(JsonElement v, string label)
    {
        if (v.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{label} 必须是对象（名字 → 数字）。");
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var e in v.EnumerateObject())
        {
            if (e.Name.Length is 0 or > 32) throw new ArgumentException($"{label} 的名字长度须为 1-32：{e.Name}");
            if (e.Value.ValueKind != JsonValueKind.Number || !double.IsFinite(e.Value.GetDouble()))
                throw new ArgumentException($"{label}.{e.Name} 必须是有限数字。");
            double x = e.Value.GetDouble();
            if (e.Name is "run_win" or "fight_win" && x is < 0 or > 1)
                throw new ArgumentException($"{label}.{e.Name} 是概率，必须在 0 到 1 之间，收到 {x}。");
            values[e.Name] = x;
            if (values.Count > MaxValues) throw new ArgumentException($"{label} 最多 {MaxValues} 项。");
        }
        return values.Count == 0 ? null : values;
    }

    private static Dictionary<string, double>? ParseValues(JsonElement root)
    {
        if (!root.TryGetProperty("values", out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return ParseValuesObject(v, "values");
    }

    /// <summary>Optional <c>candidate_values</c>: per-candidate named numbers (same length as candidates; items may be null).</summary>
    private static List<Dictionary<string, double>?>? ParseCandidateValues(JsonElement root, int expectedCount)
    {
        if (!root.TryGetProperty("candidate_values", out var cv) || cv.ValueKind == JsonValueKind.Null) return null;
        if (cv.ValueKind != JsonValueKind.Array || cv.GetArrayLength() != expectedCount)
            throw new ArgumentException($"candidate_values 必须是长度为 {expectedCount}（候选数）的数组。");
        var list = new List<Dictionary<string, double>?>(expectedCount);
        int i = 0;
        foreach (var item in cv.EnumerateArray())
        {
            list.Add(item.ValueKind == JsonValueKind.Null ? null : ParseValuesObject(item, $"candidate_values[{i}]"));
            i++;
        }
        return list;
    }

    /// <summary>Optional <c>meta</c>: arbitrary JSON object passed through to the requesting mod (capped at 64 KiB).</summary>
    private static JsonElement? ParseMeta(JsonElement root)
    {
        if (!root.TryGetProperty("meta", out var m) || m.ValueKind == JsonValueKind.Null) return null;
        if (m.ValueKind != JsonValueKind.Object) throw new ArgumentException("meta 必须是 JSON 对象。");
        if (Encoding.UTF8.GetByteCount(m.GetRawText()) > MaxMetaBytes)
            throw new ArgumentException($"meta 超过上限（{MaxMetaBytes} 字节）。");
        return m.Clone();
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

        int? choiceIndex = null;
        object? choice = null;
        if (root.TryGetProperty("choice", out var c) && c.ValueKind != JsonValueKind.Null)
        {
            choiceIndex = ProtocolV1.MatchDescriptor(r.Candidates, c);
            choice = r.Candidates[choiceIndex.Value];
        }
        double[]? scores = null;
        if (root.TryGetProperty("scores", out var sc) && sc.ValueKind != JsonValueKind.Null)
        {
            if (sc.ValueKind != JsonValueKind.Array || sc.GetArrayLength() != r.Candidates.Count)
                throw new ArgumentException($"scores 必须是长度为 {r.Candidates.Count}（候选数）的数组。");
            scores = sc.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Number ? e.GetDouble()
                : throw new ArgumentException("scores 只能包含数字。")).ToArray();
        }
        string? note = null;
        if (root.TryGetProperty("note", out var n) && n.ValueKind != JsonValueKind.Null)
            note = n.ValueKind == JsonValueKind.String ? n.GetString() : throw new ArgumentException("note 必须是字符串。");
        var values = ParseValues(root);
        var candidateValues = ParseCandidateValues(root, r.Candidates.Count);
        var meta = ParseMeta(root);
        if (choice == null && scores == null && note == null && values == null && candidateValues == null && meta == null)
            throw new ArgumentException("advice 至少要给 choice、scores、note、values、candidate_values、meta 中的一项。");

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
            choice,
            choice_index = choiceIndex,
            scores,
            note,
            values,
            candidate_values = candidateValues,
            meta,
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
