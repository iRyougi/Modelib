using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Modelib.Adapters;
using Modelib.Protocol;

namespace Modelib;

/// <summary>
/// Loopback-only TCP server speaking protocol modelib/1 (<see cref="ProtocolV1"/>): line-delimited JSON requests,
/// replies [int32 len][kind byte][body]. Every connection says hello first (protocol version, observation adapter,
/// capabilities); "status" and "close" are allowed before it.
/// Enforces single-writer ownership, per-run-session sequence-number deduplication with full config fingerprinting,
/// disconnect polling during blocking waits, drain-before-cleanup handoff, and sticky cleanup/listener fault propagation.
/// </summary>
internal static class BridgeServer
{
    public const string BridgeVersion = "0.8.0";
    public const string ExpectedGameVersion = "v0.114.0";
    public const string ReferenceEngineCommit = "f77831b";

    private static int _helloConnections;

    /// <summary>Connections that have said hello and are still open (for the in-game status line).</summary>
    public static int HelloConnections => Volatile.Read(ref _helloConnections);

    public static int Port => _port;
    private const int DefaultMutationTimeoutMs = 30_000;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false,
    };

    private sealed class MutationRecord
    {
        public required long ConnId { get; init; }
        public required long SessionEpoch { get; init; }
        public required long Seq { get; init; }
        public required string Op { get; init; }
        public required string Fingerprint { get; init; }
        public required MainThreadWorkHandle<byte[]> Handle { get; init; }
    }

    private static readonly object WriterGate = new();
    private static readonly Dictionary<long, MutationRecord> DedupBySeq = new();
    private static long _nextConnectionId;
    private static long _activeWriterConnId;
    private static long _sessionEpoch;
    private static long _stepsInCurrentEpoch;
    private static volatile string? _stickyServerFault;
    private static volatile bool _stopping;

    private static TcpListener? _listener;
    private static int _port;

    public static long ActiveWriterConnId
    {
        get { lock (WriterGate) return _activeWriterConnId; }
    }

    public static string? UnrecoverableFault =>
        _stickyServerFault ?? MainThreadDispatcher.StickyDispatcherFault ?? LiveRunController.UnrecoverableFault;

    public static string? CombinedStickyFault =>
        UnrecoverableFault ?? LiveRunController.StickyCleanupFault;

    /// <summary>
    /// Opens the loopback listener; never throws (a failure here would disable the whole mod, as a port taken by another
    /// mod did in 0.7.0). Client mode with no configured port lets the system pick a free port, so Modelib never
    /// collides with anything; with a configured port it uses that one and falls back to a free port if it is taken.
    /// Isolated mode uses exactly the launcher's port. The port in use is written to &lt;data dir&gt;/bridge.json
    /// (<see cref="DiscoveryPath"/>), where clients find it, and passed to model packages in MODELIB_PORT.
    /// </summary>
    public static void Start()
    {
        if (_listener != null) return;
        _stopping = false;

        string? rawPort = ModelibConfig.Get("MODELIB_PORT", "port");
        int? wanted = null;
        if (!string.IsNullOrWhiteSpace(rawPort))
        {
            if (int.TryParse(rawPort, out int p) && p is > 0 and <= 65535) wanted = p;
            else Log.Error($"[Modelib] 非法的 MODELIB_PORT / port 值：{rawPort}，改用系统分配的空闲端口。");
        }

        string? error = null;
        var listener = wanted is int w ? TryListen(w, out error) : null;
        if (listener == null && wanted is int taken)
        {
            if (ModelibMode.Isolated)
            {
                _stickyServerFault = $"端口 {taken} 无法监听（{error}）：隔离模式只用启动器给的端口。";
                Log.Error($"[Modelib] {_stickyServerFault}");
                return;
            }
            Log.Warn($"[Modelib] 端口 {taken} 无法监听（{error}，多半被别的程序或 mod 占用），改用系统分配的空闲端口。");
        }
        listener ??= TryListen(0, out error);
        if (listener == null)
        {
            _stickyServerFault = $"无法在 127.0.0.1 上监听（{error}）。";
            Log.Error($"[Modelib] {_stickyServerFault}");
            return;
        }

        _listener = listener;
        _port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptThread = new Thread(AcceptLoop)
        {
            Name = "Modelib.TcpAccept",
            IsBackground = true,
        };
        acceptThread.Start();
        Log.Info($"[Modelib] Listening on 127.0.0.1:{_port} (bridge={BridgeVersion}, refEngine={ReferenceEngineCommit}).");
        WriteDiscoveryFile();
    }

    /// <summary>&lt;data dir&gt;/bridge.json: <c>{"port", "pid", "bridge", "mode"}</c> of the running game (client mode only).</summary>
    public static string DiscoveryPath => Path.Combine(ModelibConfig.DataDir, "bridge.json");

    private static TcpListener? TryListen(int port, out string? error)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        // Exclusive, so no other program can bind the same port over us (SO_REUSEADDR on Windows would allow that).
        listener.ExclusiveAddressUse = true;
        try
        {
            listener.Start();
            error = null;
            return listener;
        }
        catch (SocketException ex)
        {
            listener.Stop();
            error = $"{ex.SocketErrorCode}: {ex.Message}";
            return null;
        }
    }

    private static void WriteDiscoveryFile()
    {
        if (ModelibMode.Isolated) return; // the launcher chose the port and knows it
        try
        {
            Directory.CreateDirectory(ModelibConfig.DataDir);
            string tmp = DiscoveryPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new
            {
                port = _port, pid = Environment.ProcessId, bridge = BridgeVersion, mode = ModelibMode.Name,
            }));
            File.Move(tmp, DiscoveryPath, overwrite: true);
        }
        catch (Exception ex)
        {
            // fail-open: the bridge works without the file; clients fall back to MODELIB_PORT / the old default, logged
            Log.Warn($"[Modelib] 写不了 {DiscoveryPath}：{ex.Message}");
        }
    }

    private static void AcceptLoop()
    {
        while (_listener != null && !_stopping)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch (SocketException ex) when (_stopping)
            {
                Log.Info($"[Modelib] Accept loop stopped cleanly: {ex.Message}");
                break;
            }
            catch (ObjectDisposedException) when (_stopping)
            {
                break;
            }
            catch (Exception ex)
            {
                _stickyServerFault = $"TCP 监听线程异常: {ex.GetBaseException().Message}";
                Log.Error($"[Modelib] Listener fault: {ex}");
                if (_listener == null)
                    break;
                Thread.Sleep(100);
                continue;
            }

            long connId = Interlocked.Increment(ref _nextConnectionId);
            var worker = new Thread(() => HandleClient(client, connId))
            {
                Name = $"Modelib.ClientWorker#{connId}",
                IsBackground = true,
            };
            worker.Start();
        }
    }

    private static bool IsSocketDisconnected(Socket sock)
    {
        try
        {
            return !sock.Connected || (sock.Poll(0, SelectMode.SelectRead) && sock.Available == 0);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>What one connection negotiated in hello (null until then).</summary>
    private sealed class ConnectionState
    {
        public long Id;
        public ProtocolV1.Hello? Hello;
        public IObservationEncoder? Encoder;
        public HashSet<string> Granted = new(StringComparer.Ordinal);
    }

    private static void HandleClient(TcpClient client, long connId)
    {
        bool claimedWriter = false;
        var conn = new ConnectionState { Id = connId };
        try
        {
            using (client)
            {
                client.NoDelay = true;
                Socket rawSock = client.Client;
                using NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

                while (true)
                {
                    string? line;
                    try
                    {
                        line = reader.ReadLine();
                    }
                    catch (IOException ex)
                    {
                        Log.Info($"[Modelib] Client #{connId} connection closed on read: {ex.Message}");
                        break;
                    }

                    if (line == null)
                        break;
                    if (line.Length == 0)
                        continue;

                    byte[] replyPayload;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("op", out var opProp) || opProp.ValueKind != JsonValueKind.String)
                            throw new ArgumentException("请求缺少字符串字段 \"op\"。");

                        string op = opProp.GetString()!;
                        if (op == "close")
                            break;

                        replyPayload = DispatchOp(connId, rawSock, ref claimedWriter, op, root, conn);
                    }
                    catch (IOException ioEx) when (IsSocketDisconnected(rawSock))
                    {
                        Log.Info($"[Modelib] Client #{connId} disconnected while awaiting reply: {ioEx.Message}");
                        break;
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"[Modelib] Error handling request from conn #{connId} '{line}': {ex}");
                        replyPayload = BuildErrorPayload(ex.GetBaseException().Message);
                    }

                    try
                    {
                        WriteFrame(stream, replyPayload);
                    }
                    catch (IOException ex)
                    {
                        // Reply write failed: result remains stored under its seq in DedupBySeq within this session,
                        // never re-executing the mutation!
                        Log.Info($"[Modelib] Failed writing reply frame to conn #{connId}: {ex.Message}");
                        break;
                    }
                }
            }
        }
        finally
        {
            if (conn.Encoder != null) Interlocked.Decrement(ref _helloConnections);
            AdviceBroker.Unregister(connId);
            MainThreadDispatcher.CancelUnstartedForConnection(connId, $"connection #{connId} disconnected");
            if (claimedWriter)
                ReleaseWriterOnDisconnect(connId);
        }
    }

    private static byte[] DispatchOp(long connId, Socket rawSock, ref bool claimedWriter, string op, JsonElement root, ConnectionState conn)
    {
        if (op is "resolve" or "snapshot" or "restore" or "drop" or "reseed" or "branch" or "save" or "state" or "runinfo" or "player")
            throw new NotSupportedException($"不支持: {op}");
        if (!ProtocolV1.OpsBeforeHello.Contains(op) && conn.Encoder == null)
            throw new InvalidOperationException($"请先发送 hello（协议 {ProtocolV1.Name}）再执行 {op}。");
        if (op is "unlock_all" or "abort_run" && !conn.Granted.Contains(op))
            throw new InvalidOperationException($"{op} 需要在 hello 的 capabilities 里声明 \"{op}\"。");
        if (op is "attach" or "release" && !conn.Granted.Contains(ProtocolV1.CapAttach))
            throw new InvalidOperationException($"{op} 需要在 hello 的 capabilities 里声明 \"{ProtocolV1.CapAttach}\"。");
        if (op is "advice_wait" or "advice" && !conn.Granted.Contains(ProtocolV1.CapAdvise))
            throw new InvalidOperationException($"{op} 需要在 hello 的 capabilities 里声明 \"{ProtocolV1.CapAdvise}\"。");

        return op switch
        {
            "hello" => ProtocolV1.JsonPayload(MainThreadDispatcher.RunSync(connId, "hello", () => ExecuteHelloOnMainThread(root, conn))),
            "status" => ProtocolV1.JsonPayload(MainThreadDispatcher.RunSync(connId, "status", BuildStatusPayloadOnMainThread)),
            "abort_run" => ProtocolV1.JsonPayload(ExecuteSessionEndOp(connId, rawSock, ref claimedWriter, root, "abort_run", async () =>
            {
                await LiveRunController.AbortAndCleanupOnDisconnectAsync(throwOnError: true);
                LiveRunController.ClearRecoverableCleanupFault();
            })),
            "release" => ProtocolV1.JsonPayload(ExecuteSessionEndOp(connId, rawSock, ref claimedWriter, root, "release", () =>
            {
                LiveRunController.ReleaseOnMainThread();
                return Task.CompletedTask;
            })),
            "unlock_all" => ProtocolV1.JsonPayload(ExecuteMutatingOp(connId, rawSock, ref claimedWriter, op, root, conn.Encoder!, conn.Granted.Contains(ProtocolV1.CapVisibleState))),
            // reset / step results are complete decision-frame payloads (LiveRunController builds them).
            "advice_wait" => AdviceBroker.Wait(connId, GetIntOrDefault(root, "wait_timeout_ms", 30_000)),
            "advice" => AdviceBroker.Answer(connId, root),
            "reset" or "step" or "attach" => ExecuteMutatingOp(connId, rawSock, ref claimedWriter, op, root, conn.Encoder!, conn.Granted.Contains(ProtocolV1.CapVisibleState)),
            _ => throw new NotImplementedException($"未实现: {op}"),
        };
    }

    /// <summary>
    /// hello: checks the protocol version and capabilities, opens the requested observation adapter for this connection
    /// and replies with what was granted. A connection may say hello again to switch adapter between runs.
    /// </summary>
    private static byte[] ExecuteHelloOnMainThread(JsonElement root, ConnectionState conn)
    {
        var hello = ProtocolV1.ParseHello(root);
        if (TestSpeed.Competition && hello.Capabilities.Contains("test_speed"))
            throw new NotSupportedException("比赛模式（MODELIB_COMPETITION=1）下不提供 test_speed。");
        foreach (string isolatedOnly in new[] { "unlock_all", "test_speed" })
            if (hello.Capabilities.Contains(isolatedOnly))
                ModelibMode.RequireIsolated(isolatedOnly);
        var entry = AdapterRegistry.Get(hello.AdapterId);
        IObservationEncoder encoder = entry.Adapter.Open(hello.AdapterParams);

        if (hello.Capabilities.Contains(ProtocolV1.CapAdvise))
            AdviceBroker.Register(conn.Id, encoder, hello.Capabilities.Contains(ProtocolV1.CapVisibleState));
        else
            AdviceBroker.Unregister(conn.Id);
        if (conn.Encoder == null) Interlocked.Increment(ref _helloConnections);
        conn.Hello = hello;
        conn.Encoder = encoder;
        conn.Granted = new HashSet<string>(hello.Capabilities, StringComparer.Ordinal);

        var response = new
        {
            protocol = ProtocolV1.Name,
            bridge_version = BridgeVersion,
            game_version = ReleaseInfoManager.Instance.ReleaseInfo?.Version ?? "unknown",
            expected_game_version = ExpectedGameVersion,
            competition = TestSpeed.Competition,
            mode = ModelibMode.Name,
            catalog_loaded = LiveHooks.CatalogLoaded,
            adapter = new
            {
                id = entry.Adapter.Id,
                version = entry.Adapter.Version,
                source = entry.Source,
                sha256 = entry.Sha256,
                fingerprint = encoder.Fingerprint,
                info = encoder.Info,
            },
            granted = conn.Granted.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            descriptor_version = CandidateDescriptors.Version,
            decision_kinds = Enum.GetNames(typeof(Sts2Headless.DecisionKind)),
            adapters = AdapterRegistry.DescribeAll(),
            adapter_problems = AdapterRegistry.LoadProblems,
        };
        return JsonSerializer.SerializeToUtf8Bytes(response, JsonOpts);
    }

    /// <summary>abort_run (return to the main menu) and release (stop controlling, keep the run): end the session, then
    /// give up the writer role so any connection may reset or attach next.</summary>
    private static byte[] ExecuteSessionEndOp(long connId, Socket rawSock, ref bool claimedWriter, JsonElement root, string label, Func<Task> body)
    {
        if (UnrecoverableFault is { Length: > 0 } unrec)
            throw new InvalidOperationException($"桥存在不可恢复故障（已锁死至客户端重启，拒绝同实例恢复）：{unrec}");

        int waitTimeoutMs = 15_000;
        if (root.TryGetProperty("wait_timeout_ms", out var wtProp) && wtProp.ValueKind == JsonValueKind.Number && wtProp.TryGetInt32(out int customWt) && customWt > 0)
            waitTimeoutMs = customWt;

        MainThreadWorkHandle<byte[]> handle;
        lock (WriterGate)
        {
            if (_activeWriterConnId != 0 && _activeWriterConnId != connId)
                throw new InvalidOperationException($"拒绝并发写操作：已有活动控制连接 #{_activeWriterConnId} 持有写权限。");

            _activeWriterConnId = connId;
            claimedWriter = true;
            _sessionEpoch++;
            _stepsInCurrentEpoch = 0;
            DedupBySeq.Clear();

            handle = MainThreadDispatcher.EnqueueAsync(connId, $"{label}#{connId}", async () =>
            {
                if (UnrecoverableFault is { Length: > 0 } locked)
                    throw new InvalidOperationException($"桥存在不可恢复故障（已锁死至客户端重启）：{locked}");
                await body();
                return BuildStatusPayloadOnMainThread();
            });
        }

        try
        {
            return MainThreadDispatcher.WaitForHandle(handle, waitTimeoutMs, cancelOnTimeout: true, () => IsSocketDisconnected(rawSock));
        }
        finally
        {
            if (handle.Completion.IsCompleted)
            {
                lock (WriterGate)
                {
                    if (_activeWriterConnId == connId)
                    {
                        _activeWriterConnId = 0;
                        claimedWriter = false;
                    }
                }
            }
        }
    }

    private static void ValidateMutatingRequestBeforeCache(string op, JsonElement root)
    {
        switch (op)
        {
            case "reset":
                LiveRunController.ValidateResetRequest(root);
                break;
            case "attach":
                break;
            case "step":
                LiveRunController.ValidateStepRequest(root);
                break;
            case "unlock_all":
                break;
            default:
                throw new NotImplementedException($"未实现: {op}");
        }
    }

    private static byte[] ExecuteMutatingOp(long connId, Socket rawSock, ref bool claimedWriter, string op, JsonElement root, IObservationEncoder encoder, bool visibleState)
    {
        if (!root.TryGetProperty("seq", out var seqProp) || seqProp.ValueKind != JsonValueKind.Number || !seqProp.TryGetInt64(out long seq))
            throw new ArgumentException($"状态变更请求 '{op}' 必须携带整数序号字段 \"seq\"。");

        // Revision 9 A8: validate request BEFORE consulting DedupBySeq cache so unsupported flags
        // (e.g. replay/reseed/branch on a 0-step same-seq retry) are always rejected immediately!
        ValidateMutatingRequestBeforeCache(op, root);

        if (CombinedStickyFault is { Length: > 0 } stickyFault)
            throw new InvalidOperationException($"桥处于未恢复的故障状态（请先执行 abort_run 恢复或重启客户端）：{stickyFault}");

        int waitTimeoutMs = DefaultMutationTimeoutMs;
        if (root.TryGetProperty("wait_timeout_ms", out var wtProp) && wtProp.ValueKind == JsonValueKind.Number && wtProp.TryGetInt32(out int customWt) && customWt > 0)
            waitTimeoutMs = customWt;

        string fingerprint = BuildRequestFingerprint(op, root, encoder, visibleState);
        JsonElement clonedReq = root.Clone();

        MutationRecord record;
        bool isDuplicate = false;

        lock (WriterGate)
        {
            if (_activeWriterConnId != 0 && _activeWriterConnId != connId)
                throw new InvalidOperationException($"拒绝并发写操作：已有活动控制连接 #{_activeWriterConnId} 持有写权限。");

            _activeWriterConnId = connId;
            claimedWriter = true;

            // Per-run-session dedup:
            // If op == "reset", ONLY reuse an existing record if it belongs to the CURRENT session epoch with 0 steps taken
            // (i.e. same-seq retry of an in-flight/just-completed reset before any step ran). Otherwise start a fresh session epoch!
            if (op is "reset" or "attach")
            {
                if (DedupBySeq.TryGetValue(seq, out var existingReset)
                    && !existingReset.Handle.IsCanceledBeforeStart
                    && existingReset.ConnId == connId
                    && existingReset.SessionEpoch == _sessionEpoch
                    && existingReset.Op == op
                    && _stepsInCurrentEpoch == 0)
                {
                    if (!string.Equals(existingReset.Fingerprint, fingerprint, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"同一会话内序号 seq={seq} 已被用于不同配置的 reset（已有 {existingReset.Fingerprint}，本次 {fingerprint}）。");
                    }
                    record = existingReset;
                    isDuplicate = true;
                }
                else
                {
                    _sessionEpoch++;
                    _stepsInCurrentEpoch = 0;
                    DedupBySeq.Clear();
                    var handle = MainThreadDispatcher.EnqueueAsync(
                        connId,
                        $"reset#epoch={_sessionEpoch}#seq={seq}",
                        () => ExecuteMutationOnMainThreadAsync(op, clonedReq, encoder, visibleState));
                    record = new MutationRecord
                    {
                        ConnId = connId,
                        SessionEpoch = _sessionEpoch,
                        Seq = seq,
                        Op = op,
                        Fingerprint = fingerprint,
                        Handle = handle,
                    };
                    DedupBySeq[seq] = record;
                }
            }
            else if (DedupBySeq.TryGetValue(seq, out var existing) && !existing.Handle.IsCanceledBeforeStart)
            {
                if (existing.ConnId != connId
                    || existing.SessionEpoch != _sessionEpoch
                    || !string.Equals(existing.Op, op, StringComparison.Ordinal)
                    || !string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"序号 seq={seq} 已被用于不同的请求（已有 {existing.Op}:{existing.Fingerprint}，本次 {op}:{fingerprint}）。");
                }

                record = existing;
                isDuplicate = true;
            }
            else
            {
                if (op == "step")
                    _stepsInCurrentEpoch++;

                var handle = MainThreadDispatcher.EnqueueAsync(
                    connId,
                    $"{op}#epoch={_sessionEpoch}#seq={seq}",
                    () => ExecuteMutationOnMainThreadAsync(op, clonedReq, encoder, visibleState));

                record = new MutationRecord
                {
                    ConnId = connId,
                    SessionEpoch = _sessionEpoch,
                    Seq = seq,
                    Op = op,
                    Fingerprint = fingerprint,
                    Handle = handle,
                };
                DedupBySeq[seq] = record;
            }
        }

        if (isDuplicate)
        {
            Log.Info($"[Modelib] Duplicate seq={seq} op={op} ({fingerprint}): returning cached/in-flight result without re-executing.");
        }

        return MainThreadDispatcher.WaitForHandle(
            record.Handle,
            waitTimeoutMs,
            cancelOnTimeout: !isDuplicate,
            isDisconnected: () => IsSocketDisconnected(rawSock));
    }

    private static Task<byte[]> ExecuteMutationOnMainThreadAsync(string op, JsonElement req, IObservationEncoder encoder, bool visibleState) => op switch
    {
        "unlock_all" => Task.FromResult(ExecuteUnlockAllOnMainThread()),
        "reset" => LiveRunController.ResetOnMainThreadAsync(req, encoder, visibleState),
        "attach" => LiveRunController.AttachOnMainThreadAsync(req, encoder, visibleState),
        "step" => LiveRunController.StepOnMainThreadAsync(req),
        _ => throw new NotImplementedException($"未实现: {op}"),
    };

    private static string BuildRequestFingerprint(string op, JsonElement root, IObservationEncoder encoder, bool visibleState)
    {
        return op switch
        {
            "unlock_all" => "unlock_all",
            "reset" => BuildResetFingerprint(root) + "|adapter=" + encoder.Fingerprint + "|visible_state=" + (visibleState ? 1 : 0),
            "attach" => "attach|" + root.GetRawText() + "|adapter=" + encoder.Fingerprint + "|visible_state=" + (visibleState ? 1 : 0),
            "step" => $"step:{GetIntOrDefault(root, "action", -1)}:{(root.TryGetProperty("descriptor", out var dsc) ? dsc.GetRawText() : "")}",
            _ => op,
        };
    }

    private static string BuildResetFingerprint(JsonElement root)
    {
        string mode = GetStringOrDefault(root, "mode", "run");
        string gameMode = GetStringOrDefault(root, "game_mode", "standard").ToLowerInvariant();
        string character = GetStringOrDefault(root, "character", "");
        int ascension = GetIntOrDefault(root, "ascension", -1);
        string seed = GetStringOrDefault(root, "seed", "");
        int obsFmt = GetIntOrDefault(root, "obs_format", -1);
        bool snapshots = GetBoolOrDefault(root, "snapshots", false);
        bool privileged = GetBoolOrDefault(root, "privileged", false);
        bool futureContent = GetBoolOrDefault(root, "future_content", false);
        bool oracle = GetBoolOrDefault(root, "oracle", false);
        string actStart = root.TryGetProperty("act_start", out var ast) && ast.ValueKind != JsonValueKind.Null && ast.ValueKind != JsonValueKind.Undefined
            ? ast.GetRawText()
            : "null";
        int bonusHp = GetIntOrDefault(root, "bonus_hp", 0);
        int stallTurns = GetIntOrDefault(root, "stall_turns", 0);
        bool routeSummary = GetBoolOrDefault(root, "route_summary", false);
        bool loopCut = GetBoolOrDefault(root, "loop_cut", false);
        bool autoGold = GetBoolOrDefault(root, "auto_gold", true);
        bool autoRelics = GetBoolOrDefault(root, "auto_relics", true);
        bool labels = GetBoolOrDefault(root, "labels", false);

        bool hasReplay = root.TryGetProperty("replay", out _);
        bool hasReseed = root.TryGetProperty("reseed", out _);
        bool hasBranch = root.TryGetProperty("branch", out _);
        string runId = GetStringOrDefault(root, "run_id", "");

        return $"reset:mode={mode}|gm={gameMode}|ch={character}|asc={ascension}|seed={seed}|rid={runId}|fmt={obsFmt}" +
               $"|snap={snapshots}|priv={privileged}|fc={futureContent}|orc={oracle}|ast={actStart}" +
               $"|rpl={hasReplay}|rsd={hasReseed}|br={hasBranch}" +
               $"|bhp={bonusHp}|stall={stallTurns}|rs={routeSummary}|lc={loopCut}|ag={autoGold}|ar={autoRelics}|lbl={labels}";
    }

    private static string GetStringOrDefault(JsonElement root, string name, string fallback) =>
        root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? fallback) : fallback;

    private static int GetIntOrDefault(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v) ? v : fallback;

    private static bool GetBoolOrDefault(JsonElement root, string name, bool fallback) =>
        root.TryGetProperty(name, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : fallback;

    private static void ReleaseWriterOnDisconnect(long connId)
    {
        try
        {
            // 1. Wait for any already-started main-thread item from connId to exit BEFORE unsubscribing / returning to menu
            bool drained = MainThreadDispatcher.WaitForRunningForConnection(connId, 15_000);
            if (!drained)
            {
                LiveRunController.RecordUnrecoverableFault(
                    $"连接 #{connId} 断开后，已启动的主线程操作在 15000 ms 内未退出（需重启客户端）：{MainThreadDiagnostics.FormatSnapshot()}");
                return;
            }

            // 2. Run serialized cleanup on main thread after old continuations have exited
            var cleanupHandle = MainThreadDispatcher.EnqueueAsync(0, $"disconnect-cleanup#{connId}", async () =>
            {
                // Isolated: abandon the run the driver was controlling (the next driver resets). Client: keep the player's run.
                // A run the player has taken back (release / F8) is theirs: never abandon it, whatever the mode.
                await LiveRunController.AbortAndCleanupOnDisconnectAsync(throwOnError: true,
                    keepRun: !ModelibMode.Isolated || !LiveRunController.ModelInControl);
                return true;
            });
            MainThreadDispatcher.WaitForHandle(cleanupHandle, 15_000, cancelOnTimeout: true);
        }
        catch (Exception ex)
        {
            string msg = $"连接 #{connId} 断线清理失败: {ex.GetBaseException().Message}";
            LiveRunController.RecordStickyCleanupFault(msg);
            Log.Error($"[Modelib] {msg} ({ex})");
        }
        finally
        {
            lock (WriterGate)
            {
                if (_activeWriterConnId == connId)
                {
                    _activeWriterConnId = 0;
                    _sessionEpoch++;
                    _stepsInCurrentEpoch = 0;
                    DedupBySeq.Clear();
                }
            }
        }
    }

    private static byte[] BuildStatusPayloadOnMainThread()
    {
        bool onMainThread = NGame.IsMainThread();
        string gameVersion = ReleaseInfoManager.Instance.ReleaseInfo?.Version ?? "unknown";
        bool versionMismatch = !string.Equals(gameVersion, ExpectedGameVersion, StringComparison.Ordinal);
        bool startupComplete = SaveManager.Instance.IsProfileInitialized;
        bool hasActiveRun = RunManager.Instance.IsInProgress || RunManager.Instance.DebugOnlyGetState() != null;
        var currentScreen = ActiveScreenContext.Instance.GetCurrentScreen();
        string topScreenType = currentScreen?.GetType().FullName ?? "";
        bool isolatedOk = UnlockService.IsIsolatedUserDataRoot(out string isolationReason);
        UnlockSummaryDto? unlockSummary = startupComplete && currentScreen is NMainMenu ? UnlockService.TryBuildSummary() : null;

        var response = new
        {
            protocol = ProtocolV1.Name,
            bridge_version = BridgeVersion,
            game_version = gameVersion,
            expected_game_version = ExpectedGameVersion,
            version_mismatch = versionMismatch,
            reference_engine_commit = ReferenceEngineCommit,
            startup_complete = startupComplete,
            has_active_run = hasActiveRun,
            has_active_session = LiveRunController.HasActiveSession,
            active_writer_conn_id = ActiveWriterConnId,
            queued_items_count = MainThreadDispatcher.MutatingQueuedCount,
            running_items_count = MainThreadDispatcher.RunningCount,
            unrecoverable_fault = UnrecoverableFault ?? "",
            sticky_fault = CombinedStickyFault ?? "",
            game_speed = TestSpeed.Label,
            mode = ModelibMode.Name,
            control = ModelibApi.Control.ToString().ToLowerInvariant(),
            waiting_for_player = LiveRunController.WaitingForPlayer,
            run_seed = RunManager.Instance.DebugOnlyGetState()?.Rng.StringSeed,
            models = ModelPackages.List().Select(m => new { id = m.Id, roles = m.Roles, running = m.Running, runtime = m.Runtime, source = m.Source }).ToArray(),
            runtimes = ModelPackages.ListRuntimes().Select(r => new { id = r.Id, version = r.Version, source = r.Source }).ToArray(),
            play_requested = ModelPackages.PlayRequested,
            play_request_id = ModelPackages.PlayRequestId,
            play_request_options = ModelPackages.PlayRequestOptionsPayload,
            model_problems = ModelPackages.LoadProblems,
            catalog_loaded = LiveHooks.CatalogLoaded,
            catalog_problem = LiveHooks.CatalogProblem,
            game_action_exceptions = LiveHooks.GameActionExceptionCount,
            first_game_action_exception = LiveHooks.FirstGameActionException,
            game_action_exceptions_run_id = LiveHooks.GameActionExceptionRunId,
            top_screen_type = topScreenType,
            fetched_on_main_thread = onMainThread,
            isolated_userdata = isolatedOk,
            isolation_reason = isolationReason,
            unlock_summary = unlockSummary,
            adapters = AdapterRegistry.DescribeAll(),
            adapter_problems = AdapterRegistry.LoadProblems,
        };

        return JsonSerializer.SerializeToUtf8Bytes(response, JsonOpts);
    }

    private static byte[] ExecuteUnlockAllOnMainThread()
    {
        bool onMainThread = NGame.IsMainThread();
        UnlockSummaryDto summary = UnlockService.ApplyUnlockAllAndSave();
        var response = new
        {
            ok = true,
            fetched_on_main_thread = onMainThread,
            unlock_summary = summary,
        };
        return JsonSerializer.SerializeToUtf8Bytes(response, JsonOpts);
    }

    private static byte[] BuildErrorPayload(string message) => ProtocolV1.ErrorPayload(message);

    private static void WriteFrame(NetworkStream stream, byte[] payload)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BitConverter.TryWriteBytes(lenBytes, payload.Length);
        stream.Write(lenBytes);
        stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }
}
