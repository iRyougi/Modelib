using System.Collections.Concurrent;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes;

namespace Modelib;

/// <summary>
/// Handle to a queued or running main-thread operation.
/// Atomic state transitions ensure timeouts and disconnects ONLY cancel items that have not started yet,
/// while items already running on the main thread complete and retain their result for same-seq queries.
/// </summary>
internal sealed class MainThreadWorkHandle<T>
{
    private const int StateQueued = 0;
    private const int StateRunning = 1;
    private const int StateCompleted = 2;
    private const int StateCanceledBeforeStart = 3;

    private readonly Func<Task<T>> _workAsync;
    private readonly TaskCompletionSource<T> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action? _onFinishedCleanup;
    private int _state = StateQueued;

    public long ConnectionId { get; }
    public string Description { get; }
    public bool IsMutating { get; }
    public Task<T> Completion => _tcs.Task;
    public bool IsCanceledBeforeStart => Volatile.Read(ref _state) == StateCanceledBeforeStart;
    public bool HasStarted => Volatile.Read(ref _state) is StateRunning or StateCompleted;

    public MainThreadWorkHandle(long connectionId, string description, bool isMutating, Func<Task<T>> workAsync)
    {
        ConnectionId = connectionId;
        Description = description;
        IsMutating = isMutating;
        _workAsync = workAsync;
    }

    internal void SetOnFinishedCleanup(Action cleanup) => _onFinishedCleanup = cleanup;

    public bool TryCancelBeforeStart(string reason)
    {
        if (Interlocked.CompareExchange(ref _state, StateCanceledBeforeStart, StateQueued) != StateQueued)
            return false;
        _tcs.TrySetCanceled();
        _onFinishedCleanup?.Invoke();
        Log.Info($"[Modelib] Canceled unstarted queued item ({Description}): {reason}");
        return true;
    }

    public Task StartOnMainThreadAsync()
    {
        if (Interlocked.CompareExchange(ref _state, StateRunning, StateQueued) != StateQueued)
            return Task.CompletedTask;

        return ExecuteAsync();
    }

    private async Task ExecuteAsync()
    {
        long startedAt = System.Environment.TickCount64;
        if (IsMutating)
        {
            MainThreadDispatcher.RegisterRunning(ConnectionId, Description, Completion, startedAt);
            MainThreadDiagnostics.SetActiveOperation(Description);
        }
        try
        {
            T result = await _workAsync();
            Volatile.Write(ref _state, StateCompleted);
            _tcs.TrySetResult(result);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _state, StateCompleted);
            _tcs.TrySetException(ex);
        }
        finally
        {
            if (IsMutating)
            {
                MainThreadDispatcher.UnregisterRunning(Completion);
                MainThreadDiagnostics.ClearActiveOperation(Description);
            }
            _onFinishedCleanup?.Invoke();
        }
    }
}

/// <summary>
/// Dispatches synchronous status probes and strictly serialized cross-frame mutations onto the Godot main thread.
/// </summary>
internal static class MainThreadDispatcher
{
    private readonly record struct QueuedItem(bool IsMutating, Func<Task> StartFunc, string Description);

    private static readonly ConcurrentQueue<QueuedItem> MutationQueue = new();
    private static readonly ConcurrentQueue<Action> ReadOnlyQueue = new();
    private static readonly ConcurrentDictionary<long, ConcurrentDictionary<long, Func<string, bool>>> ConnCancelers = new();
    private static readonly ConcurrentDictionary<Task, (long ConnId, string Description, long StartedTickMs)> RunningHandles = new();

    private static Callable _drainCallable;
    private static bool _initialized;
    private static int _scheduled;
    private static long _nextCancelerId;
    private static Task? _activeMutationPump;
    private static volatile string? _stickyDispatcherFault;

    public static int QueuedCount => MutationQueue.Count + ReadOnlyQueue.Count;
    public static int MutatingQueuedCount => MutationQueue.Count;
    public static int RunningCount => RunningHandles.Count;
    public static string? StickyDispatcherFault => _stickyDispatcherFault;

    public static void RecordStickyFault(string fault)
    {
        if (string.IsNullOrWhiteSpace(fault)) return;
        _stickyDispatcherFault = fault;
        Log.Error($"[Modelib] Sticky dispatcher/cleanup fault recorded: {fault}");
    }

    public static void ClearStickyFault() => _stickyDispatcherFault = null;

    internal static void RegisterRunning(long connId, string description, Task completion, long startedTickMs) =>
        RunningHandles[completion] = (connId, description, startedTickMs);

    internal static void UnregisterRunning(Task completion) =>
        RunningHandles.TryRemove(completion, out _);

    public static string FormatRunningHandles()
    {
        long now = System.Environment.TickCount64;
        var items = RunningHandles.Values
            .Select(v => $"{v.Description}({Math.Max(0, now - v.StartedTickMs)}ms)")
            .ToArray();
        return items.Length == 0 ? "none" : string.Join(", ", items);
    }

    public static bool WaitForRunningForConnection(long connectionId, int timeoutMs)
    {
        var tasks = RunningHandles
            .Where(kv => kv.Value.ConnId == connectionId)
            .Select(kv => kv.Key)
            .ToArray();
        if (tasks.Length == 0)
            return true;

        // Wait for all in-flight handles to EXIT (regardless of whether they completed, faulted, or canceled),
        // never letting a faulted task throw AggregateException and skip disconnect cleanup!
        Task allExited = Task.WhenAll(tasks).ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously);
        return allExited.Wait(Math.Max(1, timeoutMs));
    }

    public static void Initialize()
    {
        if (_initialized) return;
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("MainThreadDispatcher.Initialize must be called on the Godot main thread.");
        _drainCallable = Callable.From(DrainQueue);
        MainThreadDiagnostics.AttachProcessFrameHeartbeat();
        _initialized = true;
    }

    public static MainThreadWorkHandle<T> EnqueueAsync<T>(
        long connectionId,
        string description,
        Func<Task<T>> asyncFunc,
        bool isMutating = true)
    {
        if (!_initialized)
            throw new InvalidOperationException("MainThreadDispatcher has not been initialized.");

        var handle = new MainThreadWorkHandle<T>(connectionId, description, isMutating, asyncFunc);
        if (connectionId > 0)
        {
            long cid = Interlocked.Increment(ref _nextCancelerId);
            var map = ConnCancelers.GetOrAdd(connectionId, _ => new ConcurrentDictionary<long, Func<string, bool>>());
            map[cid] = handle.TryCancelBeforeStart;
            handle.SetOnFinishedCleanup(() =>
            {
                if (ConnCancelers.TryGetValue(connectionId, out var m))
                    m.TryRemove(cid, out _);
            });
        }

        if (isMutating)
        {
            MutationQueue.Enqueue(new QueuedItem(true, handle.StartOnMainThreadAsync, description));
        }
        else
        {
            ReadOnlyQueue.Enqueue(() => _ = handle.StartOnMainThreadAsync());
        }

        ScheduleDrain();
        return handle;
    }

    public static T RunSync<T>(long connectionId, string description, Func<T> func, int timeoutMs = 15_000)
    {
        if (!_initialized)
            throw new InvalidOperationException("MainThreadDispatcher has not been initialized.");
        if (NGame.IsMainThread())
            return func();

        var handle = EnqueueAsync(connectionId, description, () => Task.FromResult(func()), isMutating: false);
        return WaitForHandle(handle, timeoutMs, cancelOnTimeout: true, isDisconnected: null);
    }

    public static T WaitForHandle<T>(
        MainThreadWorkHandle<T> handle,
        int timeoutMs,
        bool cancelOnTimeout,
        Func<bool>? isDisconnected = null)
    {
        long deadline = System.Environment.TickCount64 + Math.Max(1, timeoutMs);
        while (!handle.Completion.IsCompleted)
        {
            long rem = deadline - System.Environment.TickCount64;
            if (rem <= 0)
            {
                string diag = MainThreadDiagnostics.FormatSnapshot();
                Log.Error($"[Modelib] Main-thread wait timeout ({handle.Description}, >{timeoutMs} ms): {diag}");
                if (cancelOnTimeout)
                {
                    bool canceledQueued = handle.TryCancelBeforeStart($"wait timeout ({timeoutMs} ms)");
                    if (canceledQueued)
                        throw new TimeoutException($"等待主线程排队超时（>{timeoutMs} ms），尚未开始执行的请求已撤销：{handle.Description} | {diag}");
                }
                throw new TimeoutException($"等待主线程操作完成超时（>{timeoutMs} ms），该请求已在执行中，可用同一 seq 查询结果：{handle.Description} | {diag}");
            }

            int slice = (int)Math.Min(50L, rem);
            if (handle.Completion.Wait(slice))
                break;

            if (isDisconnected != null && isDisconnected())
            {
                handle.TryCancelBeforeStart("client socket disconnected during wait");
                throw new IOException($"客户端连接在等待主线程回复期间已断开：{handle.Description}");
            }
        }

        return handle.Completion.GetAwaiter().GetResult();
    }

    public static void CancelUnstartedForConnection(long connectionId, string reason)
    {
        if (!ConnCancelers.TryRemove(connectionId, out var map))
            return;
        foreach (var kv in map)
            kv.Value(reason);
        map.Clear();
    }

    /// <summary>
    /// Awaits the next Godot ProcessFrame on the main thread without adding any Node to SceneTree.
    /// </summary>
    public static Task NextFrameAsync()
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("NextFrameAsync 只能在 Godot 主线程上调用。");

        var tcs = new TaskCompletionSource(TaskCreationOptions.None);
        if (Engine.GetMainLoop() is SceneTree tree)
        {
            tree.Connect(
                SceneTree.SignalName.ProcessFrame,
                Callable.From(() => tcs.TrySetResult()),
                (uint)GodotObject.ConnectFlags.OneShot);
        }
        else
        {
            Callable.From(() => tcs.TrySetResult()).CallDeferred();
        }
        return tcs.Task;
    }

    private static void ScheduleDrain()
    {
        if (Interlocked.Exchange(ref _scheduled, 1) == 0)
            _drainCallable.CallDeferred();
    }

    private static void DrainQueue()
    {
        Interlocked.Exchange(ref _scheduled, 0);

        int roProcessed = 0;
        while (roProcessed < 32 && ReadOnlyQueue.TryDequeue(out var roWork))
        {
            roProcessed++;
            try
            {
                roWork();
            }
            catch (Exception ex)
            {
                RecordStickyFault($"主线程只读调度未捕获异常: {ex.GetBaseException().Message}");
            }
        }

        if ((_activeMutationPump == null || _activeMutationPump.IsCompleted) && !MutationQueue.IsEmpty)
        {
            _activeMutationPump = PumpSerializedMutationsAsync();
        }

        if (!ReadOnlyQueue.IsEmpty || ((_activeMutationPump == null || _activeMutationPump.IsCompleted) && !MutationQueue.IsEmpty))
            ScheduleDrain();
    }

    private static async Task PumpSerializedMutationsAsync()
    {
        while (MutationQueue.TryDequeue(out var item))
        {
            try
            {
                await item.StartFunc();
            }
            catch (Exception ex)
            {
                RecordStickyFault($"主线程变更调度未捕获异常 ({item.Description}): {ex.GetBaseException().Message}");
            }
        }
    }
}
