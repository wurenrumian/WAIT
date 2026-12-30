using System.Collections.Concurrent;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Protocol;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

public sealed record SessionLaunchContext(
    IReadOnlyList<string> RawArgs,
    IReadOnlyList<string> PluginDirs,
    string? SessionDir,
    string? AppendSystemPromptFile,
    string? RequestedModel);

/// <summary>
/// Manages ACP sessions, serialized per-session turns, cancellation, dialect slash commands,
/// and M0 interactive probe commands (perm / slow / /model / /context).
/// </summary>
public sealed class SessionManager
{
    private readonly IAcpDialect _dialect;
    private readonly OmpCompatSnapshot _compat;
    private readonly SessionLaunchContext _launch;
    private readonly TraceLogger _trace;
    private readonly ConcurrentDictionary<string, SessionState> _sessions = new();
    private JsonRpcPeer? _peer;
    private int _sessionSeq;

    public SessionManager(
        IAcpDialect dialect,
        OmpCompatSnapshot compat,
        SessionLaunchContext launch,
        TraceLogger trace)
    {
        _dialect = dialect;
        _compat = compat;
        _launch = launch;
        _trace = trace;
    }

    public void AttachPeer(JsonRpcPeer peer) => _peer = peer;

    public Task<JsonElement> HandleRequestAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        return method switch
        {
            "initialize" => Task.FromResult(HandleInitialize(parameters)),
            "session/new" => Task.FromResult(HandleSessionNew(parameters)),
            "session/prompt" => HandleSessionPromptAsync(parameters, ct),
            "session/set_model" => Task.FromResult(HandleSetModel(parameters)),
            _ => throw new JsonRpcException(-32601, $"Method not found: {method}"),
        };
    }

    public void HandleNotification(string method, JsonElement? parameters)
    {
        if (method == "session/cancel" && parameters is not null)
        {
            var cancelParams = parameters.Value.Deserialize(AcpJsonContext.Default.SessionCancelParams);
            if (cancelParams is not null && _sessions.TryGetValue(cancelParams.SessionId, out var session))
            {
                _trace.Log("session", $"Cancelling active turn for {cancelParams.SessionId}");
                session.CancelActiveTurn();
            }
        }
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

    private JsonElement HandleSessionNew(JsonElement? parameters)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionNewParams);
        var cwd = req?.Cwd ?? Environment.CurrentDirectory;
        var sessionId = $"w8-s{Interlocked.Increment(ref _sessionSeq)}-{Guid.NewGuid():N}"[..18];

        var availableModels = BuildAvailableModels();
        var selectedModel = ResolveInitialModel(availableModels);

        var session = new SessionState(sessionId, cwd, selectedModel, availableModels, req?.McpServers ?? []);
        _sessions[sessionId] = session;

        _trace.Log(
            "session",
            $"session/new id={sessionId} cwd={cwd} model={selectedModel} models={availableModels.Count} incomingMcp={session.IncomingMcpServers.Count}");

        var response = new SessionNewResponse(
            SessionId: sessionId,
            Models: new AcpModelsState(availableModels, selectedModel));

        return AcpJsonContext.ToElement(response, AcpJsonContext.Default.SessionNewResponse);
    }

    private JsonElement HandleSetModel(JsonElement? parameters)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionSetModelParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/set_model params.");

        var session = GetSessionOrThrow(req.SessionId);
        if (!session.TrySetModel(req.ModelId))
        {
            throw _dialect.CreateUnknownAcpModelError(req.ModelId);
        }

        return AcpJsonContext.ToElement(new SessionSetModelResponse(session.CurrentModelId), AcpJsonContext.Default.SessionSetModelResponse);
    }

    private async Task<JsonElement> HandleSessionPromptAsync(JsonElement? parameters, CancellationToken peerCt)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionPromptParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/prompt params.");

        var session = GetSessionOrThrow(req.SessionId);
        if (!session.TryBeginTurn(peerCt, out var turnCts))
        {
            throw _dialect.CreateSessionBusyError();
        }

        try
        {
            var promptText = ExtractPromptText(req.Prompt).Trim();
            session.RecordUserTurn(promptText);

            var stopReason = await ExecuteTurnAsync(session, promptText, turnCts.Token).ConfigureAwait(false);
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
            session.EndTurn(turnCts);
        }
    }

    private async Task<string> ExecuteTurnAsync(SessionState session, string promptText, CancellationToken ct)
    {
        // Dialect slash command: /model <id>
        if (promptText.StartsWith("/model", StringComparison.Ordinal))
        {
            var arg = promptText.Length > 6 ? promptText[6..].Trim() : string.Empty;
            var reply = string.IsNullOrEmpty(arg)
                ? $"Current model: {session.CurrentModelId}"
                : session.TrySetModel(arg)
                    ? _dialect.FormatModelSetReply(session.CurrentModelId)
                    : _dialect.FormatUnknownModelReply(arg);

            await SendTextChunkAsync(session.SessionId, reply, ct).ConfigureAwait(false);
            return "end_turn";
        }

        // Dialect slash command: /context
        if (promptText.Equals("/context", StringComparison.Ordinal))
        {
            var window = FindModelContextWindow(session.CurrentModelId);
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

            await SendTextChunkAsync(session.SessionId, report, ct).ConfigureAwait(false);
            return "end_turn";
        }

        // M0 probe trigger: "perm" tests full-duplex reverse session/request_permission + cancel safety.
        if (promptText.Equals("perm", StringComparison.OrdinalIgnoreCase))
        {
            return await RunPermissionProbeAsync(session, ct).ConfigureAwait(false);
        }

        // M0 probe trigger: "slow" tests multi-chunk streaming + session/cancel interruption.
        if (promptText.Equals("slow", StringComparison.OrdinalIgnoreCase))
        {
            for (var i = 1; i <= 10; i++)
            {
                ct.ThrowIfCancellationRequested();
                await SendTextChunkAsync(session.SessionId, $"[slow chunk {i}/10]\n", ct).ConfigureAwait(false);
                await Task.Delay(250, ct).ConfigureAwait(false);
            }

            return "end_turn";
        }

        // Default M0 echo streaming response (proves ACP roundtrip before M1 provider clients arrive).
        var chunks = new[]
        {
            $"[w8 M0 probe | model={session.CurrentModelId}] ",
            $"Received: {promptText}\n",
            $"Session={session.SessionId}, Cwd={session.Cwd}, PluginDirs={_launch.PluginDirs.Count}, IncomingMcp={session.IncomingMcpServers.Count}",
        };

        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            await SendTextChunkAsync(session.SessionId, chunk, ct).ConfigureAwait(false);
        }

        return "end_turn";
    }

    private async Task<string> RunPermissionProbeAsync(SessionState session, CancellationToken ct)
    {
        if (_peer is null)
        {
            throw new InvalidOperationException("Peer not attached.");
        }

        var toolCallId = $"probe-perm-{Guid.NewGuid():N}"[..18];
        var rawInput = AcpJsonContext.ToElement(
            new Dictionary<string, string> { ["command"] = "echo w8-probe" },
            AcpJsonContext.Default.DictionaryStringString);

        await SendUpdateAsync(
            session.SessionId,
            new AcpSessionUpdate(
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

        var rawOutput = AcpJsonContext.ToElement(
            new ShellRawOutput(
                Stdout: approved ? "w8-probe\n" : string.Empty,
                Stderr: approved ? string.Empty : "Rejected by user.",
                ExitCode: approved ? 0 : 1),
            AcpJsonContext.Default.ShellRawOutput);

        await SendUpdateAsync(
            session.SessionId,
            new AcpSessionUpdate(
                SessionUpdate: "tool_call_update",
                ToolCallId: toolCallId,
                Status: approved ? "completed" : "failed",
                RawOutput: rawOutput),
            ct).ConfigureAwait(false);

        await SendTextChunkAsync(
            session.SessionId,
            $"Permission outcome: {permResp.Outcome.Outcome} ({permResp.Outcome.OptionId ?? "none"}).",
            ct).ConfigureAwait(false);

        return "end_turn";
    }

    private ValueTask SendTextChunkAsync(string sessionId, string text, CancellationToken ct)
    {
        return SendUpdateAsync(
            sessionId,
            new AcpSessionUpdate(
                SessionUpdate: "agent_message_chunk",
                Content: new AcpContentBlock("text", Text: text)),
            ct);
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

    private SessionState GetSessionOrThrow(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw _dialect.CreateUnsupportedSessionError(sessionId);
        }

        return session;
    }

    private List<AcpModelInfo> BuildAvailableModels()
    {
        if (_compat.Models.Count > 0)
        {
            return _compat.Models
                .Select(m => new AcpModelInfo(m.FullId, m.Name, $"{m.Api} · {m.ContextWindow / 1000}k"))
                .ToList();
        }

        return
        [
            new AcpModelInfo("wait/echo-stub", "WAIT M0 Echo Stub", "Local ACP probe model"),
        ];
    }

    private string ResolveInitialModel(List<AcpModelInfo> available)
    {
        var candidates = new[] { _launch.RequestedModel, _compat.DefaultModelId };
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var exact = available.FirstOrDefault(m => m.ModelId.Equals(candidate, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact.ModelId;
        }

        return available[0].ModelId;
    }

    private long FindModelContextWindow(string modelId)
    {
        var found = _compat.Models.FirstOrDefault(m => m.FullId.Equals(modelId, StringComparison.OrdinalIgnoreCase));
        return found?.ContextWindow ?? 200_000;
    }

    private static string ExtractPromptText(List<AcpContentBlock> blocks)
    {
        if (blocks.Count == 0) return string.Empty;
        return string.Join("\n", blocks.Where(b => b.Type == "text" && b.Text is not null).Select(b => b.Text));
    }

    private sealed class SessionState
    {
        private readonly Lock _turnLock = new();
        private readonly List<AcpModelInfo> _models;
        private CancellationTokenSource? _activeTurnCts;

        public string SessionId { get; }
        public string Cwd { get; }
        public string CurrentModelId { get; private set; }
        public List<AcpMcpServer> IncomingMcpServers { get; }
        public long EstimatedHistoryTokens { get; private set; }

        public SessionState(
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
