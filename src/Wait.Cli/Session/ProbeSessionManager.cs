using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Protocol;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>
/// M0 probe mode dispatcher (legacy tests / WAIT_M0_PROBE=1): no config, model clients or session
/// store; echoes prompts, answers /model, /context, "perm" and "slow". Extracted from
/// <see cref="SessionManager"/>.
/// </summary>
public sealed class ProbeSessionManager : IAcpSessionDispatcher
{
    private readonly IAcpDialect _dialect;
    private readonly OmpCompatSnapshot? _compat;
    private readonly TraceLogger _trace;
    private readonly ConcurrentDictionary<string, ProbeSession> _probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingPrompt> _pending = new(StringComparer.Ordinal);
    private readonly Lock _shutdownGate = new();
    private JsonRpcPeer? _peer;
    private int _sessionSeq;
    private int _shuttingDown;

    public ProbeSessionManager(
        IAcpDialect dialect,
        OmpCompatSnapshot compat,
        TraceLogger trace)
    {
        _dialect = dialect;
        _compat = compat;
        _trace = trace;
    }

    public void AttachPeer(JsonRpcPeer peer) => _peer = peer;

    public async Task<JsonElement> HandleRequestAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        if (Volatile.Read(ref _shuttingDown) != 0)
        {
            throw new JsonRpcException(-32603, "Server is shutting down.");
        }

        switch (method)
        {
            case "initialize":
                return HandleInitialize(parameters);
            case "session/new":
            {
                var req = parameters?.Deserialize(AcpJsonContext.Default.SessionNewParams);
                var cwd = req?.Cwd ?? Environment.CurrentDirectory;
                return HandleProbeSessionNew(req, cwd);
            }
            case "session/prompt":
            {
                var req = parameters?.Deserialize(AcpJsonContext.Default.SessionPromptParams)
                    ?? throw new JsonRpcException(-32602, "Invalid session/prompt params.");
                return await HandleProbePromptAsync(req, ct).ConfigureAwait(false);
            }
            case "session/set_model":
                return HandleSetModel(parameters);
            case "session/set_mode":
                return HandleSetMode(parameters);
            case "session/load":
                throw _dialect.CreateUnsupportedSessionError("session/load");
            default:
                throw new JsonRpcException(-32601, $"Method not found: {method}");
        }
    }

    public SessionRuntime? GetRuntime(string sessionId) => null;

    public void HandleNotification(string method, JsonElement? parameters)
    {
        if (Volatile.Read(ref _shuttingDown) != 0)
        {
            return;
        }

        if (method == "session/cancel" && parameters is not null)
        {
            var cancelParams = parameters.Value.Deserialize(AcpJsonContext.Default.SessionCancelParams);
            if (cancelParams is null)
            {
                return;
            }

            _trace.Log("session", $"Cancelling active turn for {cancelParams.SessionId}");
            if (_probes.TryGetValue(cancelParams.SessionId, out var probe))
            {
                probe.CancelActiveTurn();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync(TimeSpan.FromSeconds(3), "normal", "normal").ConfigureAwait(false);
    }

    public async Task ShutdownAsync(TimeSpan timeout, string reason = "eof", string kind = "normal")
    {
        ProbeSession[] probes;
        lock (_shutdownGate)
        {
            if (Volatile.Read(ref _shuttingDown) != 0)
            {
                return;
            }

            Volatile.Write(ref _shuttingDown, 1);
            probes = _probes.Values.ToArray();
            _probes.Clear();
        }

        _ = reason;
        _ = kind;
        if (timeout < TimeSpan.Zero)
        {
            timeout = TimeSpan.Zero;
        }

        foreach (var probe in probes)
        {
            probe.CancelActiveTurn();
        }

        var pending = _pending.Values.Select(static p => p.Completion.Task).ToArray();
        if (pending.Length > 0)
        {
            var pendingBudget = timeout > TimeSpan.FromMilliseconds(1500)
                ? timeout - TimeSpan.FromMilliseconds(1500)
                : TimeSpan.FromMilliseconds(200);
            try
            {
                await Task.WhenAll(pending).WaitAsync(pendingBudget).ConfigureAwait(false);
            }
            catch
            {
                // Bounded: non-cooperative handlers are abandoned on shutdown.
            }
        }

        _probes.Clear();
    }

    private JsonElement HandleInitialize(JsonElement? parameters)
    {
        if (parameters is not null)
        {
            var init = parameters.Value.Deserialize(AcpJsonContext.Default.InitializeParams);
            _trace.Log("session", $"initialize clientProtocol={init?.ProtocolVersion}");
        }

        var response = new InitializeResponse(
            ProtocolVersion: _dialect.ProtocolVersion,
            AgentInfo: new AcpAgentInfo("wait", _dialect.AdvertisedVersion),
            AgentCapabilities: new AcpAgentCapabilities(
                LoadSession: false,
                McpCapabilities: new AcpMcpCapabilities(Http: true, Sse: false)));

        return AcpJsonContext.ToElement(response, AcpJsonContext.Default.InitializeResponse);
    }

    private JsonElement HandleSetMode(JsonElement? parameters)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionSetModeParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/set_mode params.");
        throw _dialect.CreateUnsupportedSessionError(req.SessionId);
    }

    private JsonElement HandleSetModel(JsonElement? parameters)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionSetModelParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/set_model params.");

        var probe = GetProbeOrThrow(req.SessionId);
        if (!probe.TrySetModel(req.ModelId))
        {
            throw _dialect.CreateUnknownAcpModelError(req.ModelId);
        }

        return AcpJsonContext.ToElement(new SessionSetModelResponse(probe.CurrentModelId), AcpJsonContext.Default.SessionSetModelResponse);
    }

    private JsonElement HandleProbeSessionNew(SessionNewParams? req, string cwd)
    {
        var sessionId = $"w8-s{Interlocked.Increment(ref _sessionSeq)}-{Guid.NewGuid():N}"[..18];
        var availableModels = BuildProbeModels();
        var selectedModel = ResolveProbeInitialModel(availableModels);
        var session = new ProbeSession(sessionId, cwd, selectedModel, availableModels, req?.McpServers ?? []);
        _probes[sessionId] = session;
        _trace.Log(
            "session",
            $"session/new(probe) id={sessionId} cwd={cwd} model={selectedModel} models={availableModels.Count}");

        var response = new SessionNewResponse(
            SessionId: sessionId,
            Models: new AcpModelsState(availableModels, selectedModel));
        return AcpJsonContext.ToElement(response, AcpJsonContext.Default.SessionNewResponse);
    }

    private async Task<JsonElement> HandleProbePromptAsync(SessionPromptParams req, CancellationToken peerCt)
    {
        var session = GetProbeOrThrow(req.SessionId);
        if (!session.TryBeginTurn(peerCt, out var turnCts))
        {
            throw _dialect.CreateSessionBusyError();
        }

        var pending = new PendingPrompt();
        _pending[req.SessionId] = pending;
        try
        {
            if (Volatile.Read(ref _shuttingDown) != 0)
            {
                turnCts.Cancel();
            }

            var promptText = ExtractPromptText(req.Prompt ?? []).Trim();
            session.RecordUserTurn(promptText);
            var stopReason = await ExecuteProbeTurnAsync(session, promptText, turnCts.Token).ConfigureAwait(false);
            return AcpJsonContext.ToElement(
                new SessionPromptResponse(stopReason),
                AcpJsonContext.Default.SessionPromptResponse);
        }
        catch (OperationCanceledException) when (turnCts.IsCancellationRequested && !peerCt.IsCancellationRequested)
        {
            return AcpJsonContext.ToElement(
                new SessionPromptResponse("cancelled"),
                AcpJsonContext.Default.SessionPromptResponse);
        }
        finally
        {
            _pending.TryRemove(req.SessionId, out _);
            session.EndTurn(turnCts);
            pending.Completion.TrySetResult();
        }
    }

    private async Task<string> ExecuteProbeTurnAsync(ProbeSession session, string promptText, CancellationToken ct)
    {
        if (promptText.StartsWith("/model", StringComparison.Ordinal))
        {
            var arg = promptText.Length > 6 ? promptText[6..].Trim() : string.Empty;
            var reply = string.IsNullOrEmpty(arg)
                ? $"Current model: {session.CurrentModelId}"
                : session.TrySetModel(arg)
                    ? _dialect.FormatModelSetReply(session.CurrentModelId)
                    : _dialect.FormatUnknownModelReply(arg);

            await SendUpdateAsync(session.SessionId, TextChunk(reply), ct).ConfigureAwait(false);
            return "end_turn";
        }

        if (promptText.Equals("/context", StringComparison.Ordinal))
        {
            var window = FindProbeContextWindow(session.CurrentModelId);
            var systemTokens = 1200L;
            var historyTokens = Math.Max(64L, session.EstimatedHistoryTokens);
            var reserve = Math.Max(16384L, (long)(window * 0.15));
            var free = Math.Max(0L, window - systemTokens - historyTokens - reserve);

            var report = _dialect.FormatContextReport(window, [
                new ContextCategory("System", systemTokens),
                new ContextCategory("Messages", historyTokens),
                new ContextCategory("Auto-compact buf", reserve),
                new ContextCategory("Free", free),
            ]);

            await SendUpdateAsync(session.SessionId, TextChunk(report), ct).ConfigureAwait(false);
            return "end_turn";
        }

        if (promptText.Equals("perm", StringComparison.OrdinalIgnoreCase))
        {
            return await RunPermissionProbeAsync(session, ct).ConfigureAwait(false);
        }

        if (promptText.Equals("slow", StringComparison.OrdinalIgnoreCase))
        {
            for (var i = 1; i <= 10; i++)
            {
                ct.ThrowIfCancellationRequested();
                await SendUpdateAsync(session.SessionId, TextChunk($"[slow chunk {i}/10]\n"), ct).ConfigureAwait(false);
                await Task.Delay(250, ct).ConfigureAwait(false);
            }

            return "end_turn";
        }

        var chunks = new[]
        {
            $"[w8 M0 probe | model={session.CurrentModelId}] ",
            $"Received: {promptText}\n",
            $"Session={session.SessionId}, Cwd={session.Cwd}, IncomingMcp={session.IncomingMcpServers.Count}",
        };

        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            await SendUpdateAsync(session.SessionId, TextChunk(chunk), ct).ConfigureAwait(false);
        }

        return "end_turn";
    }

    private async Task<string> RunPermissionProbeAsync(ProbeSession session, CancellationToken ct)
    {
        if (_peer is null)
        {
            throw new InvalidOperationException("Peer not attached.");
        }

        var toolCallId = $"probe-perm-{Guid.NewGuid():N}"[..18];
        var rawInput = AcpJsonContext.ToElement(
            new Dictionary<string, string> { ["command"] = "echo w8-probe" },
            AcpJsonContext.Default.DictionaryStringString);

        await SendToolUpdateAsync(
            session.SessionId,
            new AcpToolCallUpdate(
                SessionUpdate: "tool_call",
                ToolCallId: toolCallId,
                Title: "shell: echo w8-probe",
                Kind: "execute",
                Status: "pending",
                RawInput: rawInput),
            ct).ConfigureAwait(false);

        var permRequest = new RequestPermissionParams(
            SessionId: session.SessionId,
            ToolCall: new AcpPermissionToolCall(toolCallId, "shell: echo w8-probe", "execute", "pending", rawInput),
            Options:
            [
                new AcpPermissionOption("allow_once", "Allow once", "allow_once"),
                new AcpPermissionOption("allow_always", "Always allow", "allow_always"),
                new AcpPermissionOption("reject_once", "Reject", "reject_once"),
            ]);

        var permResp = await _peer.SendRequestAsync(
            "session/request_permission",
            permRequest,
            AcpJsonContext.Default.RequestPermissionParams,
            AcpJsonContext.Default.RequestPermissionResponse,
            ct).ConfigureAwait(false);

        var approved = permResp.Outcome.Outcome == "selected" &&
                       (permResp.Outcome.OptionId?.StartsWith("allow", StringComparison.OrdinalIgnoreCase) ?? false);

        var rawOutput = System.Text.Json.JsonSerializer.SerializeToElement(
            new ShellRawOutput(
                Stdout: approved ? "w8-probe\n" : string.Empty,
                Stderr: approved ? string.Empty : "Rejected by user.",
                ExitCode: approved ? 0 : 1),
            BuiltinJsonContext.Default.ShellRawOutput);

        await SendToolUpdateAsync(
            session.SessionId,
            new AcpToolCallUpdate(
                SessionUpdate: "tool_call_update",
                ToolCallId: toolCallId,
                Status: approved ? "completed" : "failed",
                RawOutput: rawOutput),
            ct).ConfigureAwait(false);

        await SendUpdateAsync(
            session.SessionId,
            TextChunk($"Permission outcome: {permResp.Outcome.Outcome} ({permResp.Outcome.OptionId ?? "none"})."),
            ct).ConfigureAwait(false);

        return "end_turn";
    }

    private ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct)
    {
        if (_peer is null)
        {
            throw new InvalidOperationException("Peer not attached.");
        }

        return _peer.SendNotificationAsync(
            "session/update",
            new SessionUpdateNotification(sessionId, update),
            AcpJsonContext.Default.SessionUpdateNotification,
            ct);
    }

    private ValueTask SendToolUpdateAsync(string sessionId, AcpToolCallUpdate update, CancellationToken ct)
    {
        if (_peer is null)
        {
            throw new InvalidOperationException("Peer not attached.");
        }

        return _peer.SendNotificationAsync(
            "session/update",
            new ToolSessionUpdateNotification(sessionId, update),
            AcpJsonContext.Default.ToolSessionUpdateNotification,
            ct);
    }

    private static AcpSessionUpdate TextChunk(string text) =>
        new(SessionUpdate: "agent_message_chunk", Content: new AcpContentBlock("text", Text: text));

    private ProbeSession GetProbeOrThrow(string sessionId)
    {
        if (!_probes.TryGetValue(sessionId, out var session))
        {
            throw _dialect.CreateUnsupportedSessionError(sessionId);
        }

        return session;
    }

    private List<AcpModelInfo> BuildProbeModels()
    {
        if (_compat is { Models.Count: > 0 })
        {
            return _compat.Models
                .Select(m => new AcpModelInfo(m.FullId, m.Name, $"{m.Api} · {m.ContextWindow / 1000}k"))
                .ToList();
        }

        return [new AcpModelInfo("wait/echo-stub", "WAIT M0 Echo Stub", "Local ACP probe model")];
    }

    private string ResolveProbeInitialModel(List<AcpModelInfo> available)
    {
        var candidates = new[] { _compat?.DefaultModelId };
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var exact = available.FirstOrDefault(m => m.ModelId.Equals(candidate, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact.ModelId;
            }
        }

        return available[0].ModelId;
    }

    private long FindProbeContextWindow(string modelId)
    {
        var found = _compat?.Models.FirstOrDefault(m => m.FullId.Equals(modelId, StringComparison.OrdinalIgnoreCase));
        return found?.ContextWindow ?? 200_000;
    }

    private static string ExtractPromptText(List<AcpContentBlock> blocks)
    {
        if (blocks.Count == 0)
        {
            return string.Empty;
        }

        return string.Join("\n", blocks.Where(b => b.Type == "text" && b.Text is not null).Select(b => b.Text));
    }

    private sealed class PendingPrompt
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ProbeSession
    {
        private readonly Lock _turnLock = new();
        private readonly List<AcpModelInfo> _models;
        private CancellationTokenSource? _activeTurnCts;

        public string SessionId { get; }
        public string Cwd { get; }
        public string CurrentModelId { get; private set; }
        public List<AcpMcpServer> IncomingMcpServers { get; }
        public long EstimatedHistoryTokens { get; private set; }

        public ProbeSession(
            string sessionId,
            string cwd,
            string initialModelId,
            List<AcpModelInfo> models,
            List<AcpMcpServer> incomingMcpServers)
        {
            SessionId = sessionId;
            Cwd = cwd;
            CurrentModelId = initialModelId;
            _models = models;
            IncomingMcpServers = incomingMcpServers;
        }

        public bool TrySetModel(string selector)
        {
            var match = _models.FirstOrDefault(m =>
                m.ModelId.Equals(selector, StringComparison.OrdinalIgnoreCase) ||
                m.ModelId.EndsWith("/" + selector, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return false;
            }

            CurrentModelId = match.ModelId;
            return true;
        }

        public void RecordUserTurn(string text)
        {
            EstimatedHistoryTokens += Math.Max(1, text.Length / 4);
        }

        public bool TryBeginTurn(CancellationToken peerCt, out CancellationTokenSource turnCts)
        {
            lock (_turnLock)
            {
                if (_activeTurnCts is not null)
                {
                    turnCts = null!;
                    return false;
                }

                _activeTurnCts = CancellationTokenSource.CreateLinkedTokenSource(peerCt);
                turnCts = _activeTurnCts;
                return true;
            }
        }

        public void CancelActiveTurn()
        {
            lock (_turnLock)
            {
                _activeTurnCts?.Cancel();
            }
        }

        public void EndTurn(CancellationTokenSource turnCts)
        {
            lock (_turnLock)
            {
                if (ReferenceEquals(_activeTurnCts, turnCts))
                {
                    _activeTurnCts = null;
                }
            }

            turnCts.Dispose();
        }
    }
}
