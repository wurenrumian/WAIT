using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

public sealed record SessionLaunchContext(IReadOnlyList<string> RawArgs);

/// <summary>
/// ACP session lifecycle: initialize, session/new (MCP + store + model selection),
/// session/prompt (real tool loop or M0 probe mode), session/cancel, session/set_model, session/load.
/// </summary>
public sealed class SessionManager : IAsyncDisposable
{
    private readonly SessionServices? _svc;
    private readonly IAcpDialect _dialect;
    private readonly OmpCompatSnapshot? _compat;
    private readonly TraceLogger _trace;
    private readonly ConcurrentDictionary<string, SessionRuntime> _runtimes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ProbeSession> _probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingPrompt> _pending = new(StringComparer.Ordinal);
    private readonly Lock _shutdownGate = new();
    private JsonRpcPeer? _peer;
    private int _sessionSeq;
    private int _shuttingDown;

    /// <summary>Real runtime constructor (M1+).</summary>
    public SessionManager(SessionServices services)
    {
        _svc = services;
        _dialect = services.Dialect;
        _trace = services.Trace;
    }

    /// <summary>M0 probe constructor (no config/model clients); keeps legacy tests &amp; WAIT_M0_PROBE=1 path.</summary>
    public SessionManager(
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
                return await HandleSessionNewAsync(parameters, ct).ConfigureAwait(false);
            case "session/prompt":
                return await HandleSessionPromptAsync(parameters, ct).ConfigureAwait(false);
            case "session/set_model":
                return HandleSetModel(parameters);
            case "session/set_mode":
                return await HandleSetModeAsync(parameters, ct).ConfigureAwait(false);
            case "session/load":
                return await HandleSessionLoadAsync(parameters, ct).ConfigureAwait(false);
            default:
                throw new JsonRpcException(-32601, $"Method not found: {method}");
        }
    }

    /// <summary>Returns the live runtime for a session id (null when unknown or in probe mode).</summary>
    public SessionRuntime? GetRuntime(string sessionId) =>
        _runtimes.TryGetValue(sessionId, out var runtime) ? runtime : null;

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
            if (_runtimes.TryGetValue(cancelParams.SessionId, out var runtime))
            {
                runtime.CancelActiveTurn();
            }

            if (_probes.TryGetValue(cancelParams.SessionId, out var probe))
            {
                probe.CancelActiveTurn();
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
                LoadSession: _svc is not null,
                McpCapabilities: new AcpMcpCapabilities(Http: true, Sse: false)));

        return AcpJsonContext.ToElement(response, AcpJsonContext.Default.InitializeResponse);
    }

    private async Task<JsonElement> HandleSessionNewAsync(JsonElement? parameters, CancellationToken ct)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionNewParams);
        var cwd = req?.Cwd ?? Environment.CurrentDirectory;
        if (_svc is null)
        {
            return HandleProbeSessionNew(req, cwd);
        }

        var runtime = await SessionRuntime.OpenAsync(
            _svc,
            this,
            cwd,
            existingSessionId: null,
            req?.McpServers ?? [],
            ct).ConfigureAwait(false);
        await RegisterRuntimeAsync(runtime).ConfigureAwait(false);
        try
        {
            await runtime.SendUsageSnapshotAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _trace.Log("warn", $"usage_update failed: {ex.Message}");
        }

        _trace.Log(
            "session",
            $"session/new id={runtime.SessionId} cwd={cwd} model={runtime.ModelId} models={runtime.Catalog.Models.Count} incomingMcp={req?.McpServers?.Count ?? 0}");

        var available = BuildAvailableModels(runtime.Catalog);
        var current = available.FirstOrDefault(m => m.ModelId == runtime.ModelId) ?? available.FirstOrDefault();
        var response = new SessionNewResponse(
            SessionId: runtime.SessionId,
            Models: available.Count > 0 && current is not null ? new AcpModelsState(available, current.ModelId) : null,
            Modes: BuildModesState(runtime.ModeId));

        try
        {
            await SendUpdateRawAsync(
                runtime.SessionId,
                new AcpSessionUpdate(
                    SessionUpdate: "available_commands_update",
                    AvailableCommands: runtime.BuildAvailableCommands().ToList()),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _trace.Log("warn", $"available_commands_update failed: {ex.Message}");
        }

        return AcpJsonContext.ToElement(response, AcpJsonContext.Default.SessionNewResponse);
    }

    private async Task<JsonElement> HandleSessionLoadAsync(JsonElement? parameters, CancellationToken ct)
    {
        if (_svc is null)
        {
            throw _dialect.CreateUnsupportedSessionError("session/load");
        }

        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionLoadParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/load params.");

        var runtime = await SessionRuntime.OpenAsync(
            _svc,
            this,
            req.Cwd ?? Environment.CurrentDirectory,
            req.SessionId,
            req.McpServers ?? [],
            ct).ConfigureAwait(false);
        await RegisterRuntimeAsync(runtime).ConfigureAwait(false);
        try
        {
            await runtime.SendUsageSnapshotAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _trace.Log("warn", $"usage_update failed: {ex.Message}");
        }

        var available = BuildAvailableModels(runtime.Catalog);
        var current = available.FirstOrDefault(m => m.ModelId == runtime.ModelId) ?? available.FirstOrDefault();
        var response = new SessionNewResponse(
            SessionId: runtime.SessionId,
            Models: available.Count > 0 && current is not null ? new AcpModelsState(available, current.ModelId) : null,
            Modes: BuildModesState(runtime.ModeId));
        return AcpJsonContext.ToElement(response, AcpJsonContext.Default.SessionNewResponse);
    }

    private async Task<JsonElement> HandleSessionPromptAsync(JsonElement? parameters, CancellationToken peerCt)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionPromptParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/prompt params.");

        if (_svc is null)
        {
            return await HandleProbePromptAsync(req, peerCt).ConfigureAwait(false);
        }

        if (!_runtimes.TryGetValue(req.SessionId, out var runtime))
        {
            throw _dialect.CreateUnsupportedSessionError(req.SessionId);
        }

        if (!runtime.TryBeginTurn(peerCt, out var turnCts))
        {
            throw _dialect.CreateSessionBusyError();
        }

        var pending = new PendingPrompt(turnCts);
        _pending[req.SessionId] = pending;
        var turnGateHeld = false;
        try
        {
            if (Volatile.Read(ref _shuttingDown) != 0)
            {
                turnCts.Cancel();
            }

            // Serialize the whole turn (maintenance + model/tool loop) against idle compaction,
            // model switches and session dispose.
            await runtime.AcquireTurnGateAsync(turnCts.Token).ConfigureAwait(false);
            turnGateHeld = true;
            // Idle flush / idle compaction run before the new turn's messages and model request.
            await runtime.RunPreTurnMaintenanceAsync(turnCts.Token).ConfigureAwait(false);
            var stopReason = await runtime.ExecuteTurnAsync(req.Prompt ?? [], turnCts.Token).ConfigureAwait(false);
            return AcpJsonContext.ToElement(
                new SessionPromptResponse(stopReason),
                AcpJsonContext.Default.SessionPromptResponse);
        }
        catch (OperationCanceledException ex) when ((turnCts.IsCancellationRequested || ex is PermissionCancelledException) && !peerCt.IsCancellationRequested)
        {
            return AcpJsonContext.ToElement(
                new SessionPromptResponse("cancelled"),
                AcpJsonContext.Default.SessionPromptResponse);
        }
        catch (MissingApiKeyException mk)
        {
            throw _dialect.CreateNoApiKeyError(mk.ProviderName);
        }
        catch (ProviderRequestException pr)
        {
            throw _dialect.CreateProviderRequestFailedError(pr.Message, pr.RetryAfterMs);
        }
        finally
        {
            if (turnGateHeld)
            {
                runtime.ReleaseTurnGate();
            }

            _pending.TryRemove(req.SessionId, out _);
            runtime.EndTurn(turnCts);
            pending.Completion.TrySetResult();
        }
    }

    private async Task<JsonElement> HandleSetModeAsync(JsonElement? parameters, CancellationToken ct)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionSetModeParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/set_mode params.");

        if (_svc is null || !_runtimes.TryGetValue(req.SessionId, out var runtime))
        {
            throw _dialect.CreateUnsupportedSessionError(req.SessionId);
        }

        if (string.IsNullOrWhiteSpace(req.ModeId) || !runtime.TrySetMode(req.ModeId))
        {
            throw new JsonRpcException(-32602, $"Unknown mode: {req.ModeId}");
        }

        try
        {
            await SendUpdateRawAsync(
                runtime.SessionId,
                new AcpSessionUpdate(
                    SessionUpdate: "current_mode_update",
                    CurrentModeId: runtime.ModeId),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _trace.Log("warn", $"current_mode_update failed: {ex.Message}");
        }

        _trace.Log("session", $"session/set_mode id={runtime.SessionId} mode={runtime.ModeId}");
        return AcpJsonContext.ToElement(new SessionSetModeResponse(), AcpJsonContext.Default.SessionSetModeResponse);
    }

    private static AcpModesState BuildModesState(string currentModeId) =>
        new(
            CurrentModeId: currentModeId,
            AvailableModes:
            [
                new AcpModeInfo(
                    Id: SessionModes.Full,
                    Name: "Full access",
                    Description: "All tools; configured permissions apply (default allow-all)."),
                new AcpModeInfo(
                    Id: SessionModes.Ask,
                    Name: "Ask",
                    Description: "Read, search and fetch run automatically; edit, shell, execute, MCP and external paths ask first."),
            ]);

    private JsonElement HandleSetModel(JsonElement? parameters)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionSetModelParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/set_model params.");

        if (_svc is not null)
        {
            if (!_runtimes.TryGetValue(req.SessionId, out var runtime))
            {
                throw _dialect.CreateUnsupportedSessionError(req.SessionId);
            }

            switch (runtime.TrySetModelForRequest(req.ModelId))
            {
                case SessionRuntime.ModelSetResult.Busy:
                    throw _dialect.CreateSessionBusyError();
                case SessionRuntime.ModelSetResult.UnknownModel:
                    throw _dialect.CreateUnknownAcpModelError(req.ModelId);
            }

            return AcpJsonContext.ToElement(new SessionSetModelResponse(runtime.ModelId), AcpJsonContext.Default.SessionSetModelResponse);
        }

        var probe = GetProbeOrThrow(req.SessionId);
        if (!probe.TrySetModel(req.ModelId))
        {
            throw _dialect.CreateUnknownAcpModelError(req.ModelId);
        }

        return AcpJsonContext.ToElement(new SessionSetModelResponse(probe.CurrentModelId), AcpJsonContext.Default.SessionSetModelResponse);
    }

    private static List<AcpModelInfo> BuildAvailableModels(ModelCatalog catalog) =>
        catalog.Models
            .Select(m => new AcpModelInfo(m.Id, m.Name, $"{m.Api} · {m.ContextWindow / 1000}k"))
            .ToList();

    // ---------------- bridge used by SessionRuntime ----------------

    internal ValueTask SendUpdateRawAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct)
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

    internal ValueTask SendUpdateRawAsync(string sessionId, AcpToolCallUpdate update, CancellationToken ct)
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

    internal Task<RequestPermissionResponse> RequestPermissionAsync(
        string sessionId,
        RequestPermissionParams request,
        CancellationToken ct)
    {
        if (_peer is null)
        {
            throw new InvalidOperationException("Peer not attached.");
        }

        var withSession = request with { SessionId = sessionId };
        return _peer.SendRequestAsync(
            "session/request_permission",
            withSession,
            AcpJsonContext.Default.RequestPermissionParams,
            AcpJsonContext.Default.RequestPermissionResponse,
            ct);
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync(TimeSpan.FromSeconds(3), "normal", "normal").ConfigureAwait(false);
    }

    /// <summary>
    /// Bounded shutdown of every live session: rejects new frames, cancels active turns (real and
    /// probe), waits up to the budget for prompt handlers to settle, then disposes each runtime
    /// concurrently (each writes session_exit + flushes + releases its lock before slower cleanup).
    /// Idempotent; safe with multiple concurrent sessions.
    /// </summary>
    public async Task ShutdownAsync(TimeSpan timeout, string reason = "eof", string kind = "normal")
    {
        SessionRuntime[] runtimes;
        lock (_shutdownGate)
        {
            if (Volatile.Read(ref _shuttingDown) != 0)
            {
                return;
            }

            Volatile.Write(ref _shuttingDown, 1);
            runtimes = _runtimes.Values.ToArray();
            _runtimes.Clear();
        }

        if (timeout < TimeSpan.Zero)
        {
            timeout = TimeSpan.Zero;
        }

        var stopwatch = Stopwatch.StartNew();
        foreach (var runtime in runtimes)
        {
            try
            {
                runtime.CancelActiveTurn();
            }
            catch (Exception ex)
            {
                _trace.Log("warn", $"cancel active turn failed: {ex.Message}");
            }
        }

        foreach (var probe in _probes.Values)
        {
            probe.CancelActiveTurn();
        }

        var pending = _pending.Values.Select(static p => p.Completion.Task).ToArray();
        if (pending.Length > 0)
        {
            // Reserve a slice of the budget so runtimes still get to run their synchronous
            // session_exit/lock teardown even when a turn handler ignores cancellation.
            var pendingBudget = timeout > TimeSpan.FromMilliseconds(1500)
                ? timeout - TimeSpan.FromMilliseconds(1500)
                : TimeSpan.FromMilliseconds(200);
            try
            {
                await Task.WhenAll(pending).WaitAsync(pendingBudget).ConfigureAwait(false);
            }
            catch
            {
                // Bounded: non-cooperative handlers are abandoned; runtime dispose still runs.
            }
        }

        if (runtimes.Length > 0)
        {
            var remaining = timeout - stopwatch.Elapsed;
            if (remaining < TimeSpan.FromMilliseconds(200))
            {
                remaining = TimeSpan.FromMilliseconds(200);
            }

            var disposeTasks = new Task[runtimes.Length];
            for (var i = 0; i < runtimes.Length; i++)
            {
                disposeTasks[i] = DisposeRuntimeSafeAsync(runtimes[i], reason, kind);
            }

            try
            {
                await Task.WhenAll(disposeTasks).WaitAsync(remaining).ConfigureAwait(false);
            }
            catch
            {
                // Bounded: critical session_exit + lock release happen synchronously in dispose.
            }
        }

        _runtimes.Clear();
        _probes.Clear();
    }

    /// <summary>
    /// Registers a freshly opened runtime unless shutdown raced the open (in which case the runtime
    /// is disposed immediately instead of leaking). Replacing an existing runtime disposes the old one.
    /// </summary>
    private async Task RegisterRuntimeAsync(SessionRuntime runtime)
    {
        SessionRuntime? displaced = null;
        var shuttingDown = false;
        lock (_shutdownGate)
        {
            if (Volatile.Read(ref _shuttingDown) != 0)
            {
                shuttingDown = true;
            }
            else
            {
                if (_runtimes.TryGetValue(runtime.SessionId, out var existing)
                    && !ReferenceEquals(existing, runtime))
                {
                    displaced = existing;
                }

                _runtimes[runtime.SessionId] = runtime;
            }
        }

        if (shuttingDown)
        {
            await DisposeRuntimeSafeAsync(runtime, "shutdown", "normal").ConfigureAwait(false);
            throw new JsonRpcException(-32603, "Server is shutting down.");
        }

        if (displaced is not null)
        {
            await DisposeRuntimeSafeAsync(displaced, "normal", "normal").ConfigureAwait(false);
        }
    }

    private async Task DisposeRuntimeSafeAsync(SessionRuntime runtime, string reason, string kind)
    {
        try
        {
            await runtime.DisposeAsync(reason, kind).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _trace.Log("warn", $"session dispose failed: {ex.Message}");
        }
    }

    private sealed record PendingPrompt(CancellationTokenSource TurnCts)
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // ---------------- M0 probe mode (legacy tests / WAIT_M0_PROBE=1) ----------------

    private readonly ConcurrentDictionary<string, List<AcpModelInfo>> _probeModels = new();
    private List<AcpModelInfo> _probeModelList = [];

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

        var pending = new PendingPrompt(turnCts);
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

            await SendUpdateRawAsync(session.SessionId, TextChunk(reply), ct).ConfigureAwait(false);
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

            await SendUpdateRawAsync(session.SessionId, TextChunk(report), ct).ConfigureAwait(false);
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
                await SendUpdateRawAsync(session.SessionId, TextChunk($"[slow chunk {i}/10]\n"), ct).ConfigureAwait(false);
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
            await SendUpdateRawAsync(session.SessionId, TextChunk(chunk), ct).ConfigureAwait(false);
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

        await SendUpdateRawAsync(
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

        var rawOutput = JsonSerializer.SerializeToElement(
            new ShellRawOutput(
                Stdout: approved ? "w8-probe\n" : string.Empty,
                Stderr: approved ? string.Empty : "Rejected by user.",
                ExitCode: approved ? 0 : 1),
            BuiltinJsonContext.Default.ShellRawOutput);

        await SendUpdateRawAsync(
            session.SessionId,
            new AcpToolCallUpdate(
                SessionUpdate: "tool_call_update",
                ToolCallId: toolCallId,
                Status: approved ? "completed" : "failed",
                RawOutput: rawOutput),
            ct).ConfigureAwait(false);

        await SendUpdateRawAsync(
            session.SessionId,
            TextChunk($"Permission outcome: {permResp.Outcome.Outcome} ({permResp.Outcome.OptionId ?? "none"})."),
            ct).ConfigureAwait(false);

        return "end_turn";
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
