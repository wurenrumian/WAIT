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
/// session/prompt (real tool loop), session/cancel, session/set_model, session/load.
/// Implements <see cref="ISessionHostSink"/> so <see cref="SessionRuntime"/> never depends on this
/// concrete type. The M0 probe constructor delegates to <see cref="ProbeSessionManager"/>.
/// </summary>
public sealed class SessionManager : IAcpSessionDispatcher, ISessionHostSink
{
    private readonly SessionServices? _svc;
    private readonly Func<string, SessionServices>? _workspaceFactory;
    private readonly IAcpDialect _dialect;
    private readonly TraceLogger _trace;
    private readonly ConcurrentDictionary<string, SessionRuntime> _runtimes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _disposing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingPrompt> _pending = new(StringComparer.Ordinal);
    private readonly Lock _shutdownGate = new();
    private readonly ProbeSessionManager? _probe;
    private JsonRpcPeer? _peer;
    private int _shuttingDown;

    /// <summary>Real runtime constructor (M1+).</summary>
    public SessionManager(SessionServices services) : this(services, null)
    {
    }

    /// <summary>
    /// Real runtime constructor with a per-workspace snapshot factory. Each opened session builds
    /// its own configuration/catalog/permissions/skills/commands from its working directory;
    /// process-wide transport, HTTP, filesystem and process primitives stay shared.
    /// </summary>
    public SessionManager(SessionServices services, Func<string, SessionServices>? workspaceFactory)
    {
        _svc = services;
        _workspaceFactory = workspaceFactory;
        _dialect = services.Dialect;
        _trace = services.Trace;
    }

    /// <summary>M0 probe constructor (no config/model clients); forwards to <see cref="ProbeSessionManager"/>.</summary>
    public SessionManager(
        IAcpDialect dialect,
        OmpCompatSnapshot compat,
        TraceLogger trace)
    {
        _dialect = dialect;
        _trace = trace;
        _probe = new ProbeSessionManager(dialect, compat, trace);
    }

    public void AttachPeer(JsonRpcPeer peer)
    {
        if (_probe is not null)
        {
            _probe.AttachPeer(peer);
            return;
        }

        _peer = peer;
    }

    public Task<JsonElement> HandleRequestAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        if (_probe is not null)
        {
            return _probe.HandleRequestAsync(method, parameters, ct);
        }

        return HandleRealRequestAsync(method, parameters, ct);
    }

    private async Task<JsonElement> HandleRealRequestAsync(string method, JsonElement? parameters, CancellationToken ct)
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
                return await HandleSetModelAsync(parameters, ct).ConfigureAwait(false);
            case "session/set_config_option":
                return await HandleSetConfigOptionAsync(parameters, ct).ConfigureAwait(false);
            case "session/set_mode":
                return await HandleSetModeAsync(parameters, ct).ConfigureAwait(false);
            case "session/load":
                return await HandleSessionLoadAsync(parameters, ct).ConfigureAwait(false);
            case "session/close":
                return await HandleSessionCloseAsync(parameters, ct).ConfigureAwait(false);
            case "session/delete":
                return await HandleSessionDeleteAsync(parameters, ct).ConfigureAwait(false);
            default:
                throw new JsonRpcException(-32601, $"Method not found: {method}");
        }
    }

    /// <summary>Returns the live runtime for a session id (null when unknown or in probe mode).</summary>
    public SessionRuntime? GetRuntime(string sessionId) =>
        _runtimes.TryGetValue(sessionId, out var runtime) ? runtime : null;

    public void HandleNotification(string method, JsonElement? parameters)
    {
        if (_probe is not null)
        {
            _probe.HandleNotification(method, parameters);
            return;
        }

        if (Volatile.Read(ref _shuttingDown) != 0)
        {
            return;
        }

        if (method == "session/cancel")
        {
            var sessionId = SessionNotificationParams.TryReadCancelSessionId(parameters);
            if (sessionId is null)
            {
                return;
            }

            _trace.Log("session", $"Cancelling active turn for {sessionId}");
            if (_runtimes.TryGetValue(sessionId, out var runtime))
            {
                runtime.CancelActiveTurn();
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
                McpCapabilities: new AcpMcpCapabilities(Http: true, Sse: false),
                PromptCapabilities: new AcpPromptCapabilities(Image: true),
                SessionCapabilities: new AcpSessionCapabilities(
                    Delete: new AcpSessionCapability(),
                    Close: new AcpSessionCapability())));

        return AcpJsonContext.ToElement(response, AcpJsonContext.Default.InitializeResponse);
    }

    private SessionServices ResolveWorkspaceServices(string cwd) =>
        _workspaceFactory is null ? _svc! : _workspaceFactory(NormalizeCwd(cwd));

    private static string NormalizeCwd(string cwd)
    {
        try
        {
            return Path.GetFullPath(cwd);
        }
        catch
        {
            return cwd;
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        static string Trim(string path) =>
            path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        try
        {
            return string.Equals(Trim(Path.GetFullPath(left)), Trim(Path.GetFullPath(right)), comparison);
        }
        catch
        {
            return string.Equals(Trim(left), Trim(right), comparison);
        }
    }

    private async Task<JsonElement> HandleSessionNewAsync(JsonElement? parameters, CancellationToken ct)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionNewParams);
        var cwd = NormalizeCwd(req?.Cwd ?? Environment.CurrentDirectory);
        var started = Stopwatch.StartNew();
        var workspaceServices = ResolveWorkspaceServices(cwd);

        var runtime = await SessionRuntime.OpenAsync(
            workspaceServices,
            this,
            cwd,
            existingSessionId: null,
            req?.McpServers ?? [],
            ct).ConfigureAwait(false);
        await RegisterRuntimeAsync(runtime).ConfigureAwait(false);
        await SendOpenedSessionInitializationAsync(runtime, ct).ConfigureAwait(false);

        _trace.Log(
            "session",
            $"session/new id={runtime.SessionId} cwd={cwd} model={runtime.ModelId} models={runtime.Catalog.Models.Count} incomingMcp={req?.McpServers?.Count ?? 0} elapsedMs={started.ElapsedMilliseconds}");

        return BuildSessionOpenedResponse(runtime);
    }

    private async Task<JsonElement> HandleSessionLoadAsync(JsonElement? parameters, CancellationToken ct)
    {
        if (_svc is null)
        {
            throw _dialect.CreateUnsupportedSessionError("session/load");
        }

        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionLoadParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/load params.");
        var started = Stopwatch.StartNew();
        var root = SessionStore.ResolveRoot(_svc.SessionRootOverride);
        var sessionFile = SessionStore.FindSessionFile(root, req.SessionId);
        string? storedCwd = null;
        if (sessionFile is not null &&
            SessionFileScan.TryReadHeader(sessionFile, out var headerCwd) &&
            !string.IsNullOrWhiteSpace(headerCwd))
        {
            storedCwd = NormalizeCwd(headerCwd);
        }

        if (storedCwd is not null && req.Cwd is not null && !PathsEqual(storedCwd, req.Cwd))
        {
            throw new JsonRpcException(
                -32602,
                $"Session '{req.SessionId}' was created for cwd '{storedCwd}', not '{req.Cwd}'.");
        }

        var cwd = storedCwd ?? NormalizeCwd(req.Cwd ?? Environment.CurrentDirectory);
        var workspaceServices = ResolveWorkspaceServices(cwd);
        var runtime = await SessionRuntime.OpenAsync(
            workspaceServices,
            this,
            cwd,
            req.SessionId,
            req.McpServers ?? [],
            ct).ConfigureAwait(false);
        await RegisterRuntimeAsync(runtime).ConfigureAwait(false);
        await SendOpenedSessionInitializationAsync(runtime, ct).ConfigureAwait(false);

        _trace.Log(
            "session",
            $"session/load id={runtime.SessionId} cwd={cwd} model={runtime.ModelId} models={runtime.Catalog.Models.Count} incomingMcp={req.McpServers?.Count ?? 0} elapsedMs={started.ElapsedMilliseconds}");

        return BuildSessionOpenedResponse(runtime);
    }

    /// <summary>
    /// Shared post-open initialization for session/new and session/load: usage snapshot and the
    /// available_commands_update notification.
    /// </summary>
    private async Task SendOpenedSessionInitializationAsync(SessionRuntime runtime, CancellationToken ct)
    {
        await SendUsageSnapshotSafeAsync(runtime, ct).ConfigureAwait(false);

        try
        {
            await SendUpdateAsync(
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
    }

    private static JsonElement BuildSessionOpenedResponse(SessionRuntime runtime)
    {
        var available = BuildAvailableModels(runtime.Catalog);
        var current = available.FirstOrDefault(m => m.ModelId == runtime.ModelId) ?? available.FirstOrDefault();
        var configOptions = runtime.BuildConfigOptions();
        var response = new SessionNewResponse(
            SessionId: runtime.SessionId,
            Models: available.Count > 0 && current is not null ? new AcpModelsState(available, current.ModelId) : null,
            Modes: BuildModesState(runtime.ModeId),
            ConfigOptions: configOptions.Count > 0 ? configOptions : null);
        return AcpJsonContext.ToElement(response, AcpJsonContext.Default.SessionNewResponse);
    }

    private async Task<JsonElement> HandleSessionPromptAsync(JsonElement? parameters, CancellationToken peerCt)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionPromptParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/prompt params.");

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

    private async Task<JsonElement> HandleSessionCloseAsync(JsonElement? parameters, CancellationToken ct)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionCloseParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/close params.");
        if (string.IsNullOrWhiteSpace(req.SessionId))
        {
            throw new JsonRpcException(-32602, "Invalid session/close params.");
        }

        await StartDisposingRuntimeAsync(req.SessionId, "normal", "normal").ConfigureAwait(false);
        _trace.Log("session", $"session/close id={req.SessionId}");

        return AcpJsonContext.ToElement(new SessionCloseResponse(), AcpJsonContext.Default.SessionCloseResponse);
    }

    private async Task<JsonElement> HandleSessionDeleteAsync(JsonElement? parameters, CancellationToken ct)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionDeleteParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/delete params.");
        if (!SessionStore.IsValidSessionId(req.SessionId))
        {
            throw new JsonRpcException(-32602, "Invalid session/delete params.");
        }

        await StartDisposingRuntimeAsync(req.SessionId, "deleted", "normal").ConfigureAwait(false);

        var root = SessionStore.ResolveRoot(_svc!.SessionRootOverride);
        var deleted = false;
        if (SessionStore.FindSessionFile(root, req.SessionId) is not null)
        {
            // Same exclusive check as CLI remove: a live holder (this process or another) must
            // release the session before its log can be deleted.
            if (!SessionLock.TryAcquire(req.SessionId, root, out var deleteLock) || deleteLock is null)
            {
                throw _dialect.CreateSessionBusyError();
            }

            try
            {
                deleted = SessionStore.DeleteSessionFile(root, req.SessionId);
            }
            finally
            {
                deleteLock.Release();
            }
        }

        _trace.Log("session", $"session/delete id={req.SessionId} deleted={deleted}");
        return AcpJsonContext.ToElement(new SessionDeleteResponse(), AcpJsonContext.Default.SessionDeleteResponse);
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
            await SendUpdateAsync(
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

    private async Task<JsonElement> HandleSetModelAsync(JsonElement? parameters, CancellationToken ct)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionSetModelParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/set_model params.");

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

        await SendConfigOptionUpdateAsync(runtime, ct).ConfigureAwait(false);
        await SendUsageSnapshotSafeAsync(runtime, ct).ConfigureAwait(false);
        return AcpJsonContext.ToElement(new SessionSetModelResponse(runtime.ModelId), AcpJsonContext.Default.SessionSetModelResponse);
    }

    private async Task SendUsageSnapshotSafeAsync(SessionRuntime runtime, CancellationToken ct)
    {
        try
        {
            await runtime.SendUsageSnapshotAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _trace.Log("warn", $"usage_update failed: {ex.Message}");
        }
    }

    private async Task<JsonElement> HandleSetConfigOptionAsync(JsonElement? parameters, CancellationToken ct)
    {
        var req = parameters?.Deserialize(AcpJsonContext.Default.SessionSetConfigOptionParams)
            ?? throw new JsonRpcException(-32602, "Invalid session/set_config_option params.");

        if (!_runtimes.TryGetValue(req.SessionId, out var runtime))
        {
            throw _dialect.CreateUnsupportedSessionError(req.SessionId);
        }

        if (req.Value.ValueKind != JsonValueKind.String)
        {
            throw new JsonRpcException(-32602, $"Invalid value for config option: {req.ConfigId}");
        }

        switch (runtime.TrySetConfigOptionForRequest(req.ConfigId, req.Value.GetString()))
        {
            case SessionRuntime.ConfigOptionSetResult.Busy:
                throw _dialect.CreateSessionBusyError();
            case SessionRuntime.ConfigOptionSetResult.UnknownOption:
                throw new JsonRpcException(-32602, $"Unknown config option: {req.ConfigId}");
            case SessionRuntime.ConfigOptionSetResult.InvalidValue:
                throw new JsonRpcException(-32602, $"Invalid value for config option: {req.ConfigId}");
        }

        var configOptions = runtime.BuildConfigOptions();
        await SendUpdateAsync(
            runtime.SessionId,
            new AcpSessionUpdate(SessionUpdate: "config_option_update", ConfigOptions: configOptions),
            ct).ConfigureAwait(false);
        // The context window can differ across effort variants; keep the client's usage snapshot current.
        await SendUsageSnapshotSafeAsync(runtime, ct).ConfigureAwait(false);
        return AcpJsonContext.ToElement(
            new SessionSetConfigOptionResponse(configOptions),
            AcpJsonContext.Default.SessionSetConfigOptionResponse);
    }

    private async Task SendConfigOptionUpdateAsync(SessionRuntime runtime, CancellationToken ct)
    {
        try
        {
            var configOptions = runtime.BuildConfigOptions();
            await SendUpdateAsync(
                runtime.SessionId,
                new AcpSessionUpdate(SessionUpdate: "config_option_update", ConfigOptions: configOptions),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _trace.Log("warn", $"config_option_update failed: {ex.Message}");
        }
    }

    private static List<AcpModelInfo> BuildAvailableModels(ModelCatalog catalog) =>
        ModelSelection.BuildAvailableModels(catalog);

    // ---------------- ISessionHostSink ----------------

    public ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct)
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

    public ValueTask SendToolUpdateAsync(string sessionId, AcpToolCallUpdate update, CancellationToken ct)
    {
        if (_peer is null)
        {
            throw new InvalidOperationException("Peer not attached.");
        }

        var fitted = ToolDisplayBudget.FitToolUpdate(sessionId, update, _trace);
        return _peer.SendNotificationAsync(
            "session/update",
            new ToolSessionUpdateNotification(sessionId, fitted),
            AcpJsonContext.Default.ToolSessionUpdateNotification,
            ct);
    }

    public Task<RequestPermissionResponse> RequestPermissionAsync(
        RequestPermissionParams request,
        CancellationToken ct) =>
        RequestPermissionAsync(request.SessionId, request, ct);

    private Task<RequestPermissionResponse> RequestPermissionAsync(
        string sessionId,
        RequestPermissionParams request,
        CancellationToken ct)
    {
        if (_peer is null)
        {
            throw new InvalidOperationException("Peer not attached.");
        }

        var withSession = ToolDisplayBudget.FitPermissionRequest(sessionId, request, _trace) with { SessionId = sessionId };
        return _peer.SendRequestAsync(
            "session/request_permission",
            withSession,
            AcpJsonContext.Default.RequestPermissionParams,
            AcpJsonContext.Default.RequestPermissionResponse,
            ct);
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync(ShutdownTimeout, "normal", "normal").ConfigureAwait(false);
    }

    private TimeSpan ShutdownTimeout => TimeSpan.FromMilliseconds(
        _svc?.Config.Runtime?.ShutdownTimeoutMs is > 0 ? _svc.Config.Runtime.ShutdownTimeoutMs : RuntimeConfig.DefaultShutdownTimeoutMs);

    /// <summary>
    /// Bounded shutdown of every live session: rejects new frames, cancels active turns (real and
    /// probe), waits up to the budget for prompt handlers to settle, then disposes each runtime
    /// concurrently (each writes session_exit + flushes + releases its lock before slower cleanup).
    /// Idempotent; safe with multiple concurrent sessions.
    /// </summary>
    public async Task ShutdownAsync(TimeSpan timeout, string reason = "eof", string kind = "normal")
    {
        if (_probe is not null)
        {
            await _probe.ShutdownAsync(timeout, reason, kind).ConfigureAwait(false);
            return;
        }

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

    /// <summary>
    /// Removes a live runtime (if any) and returns the shared disposal task. Concurrent callers
    /// for the same session await the same completion instead of returning before cleanup ends.
    /// </summary>
    private Task StartDisposingRuntimeAsync(string sessionId, string reason, string kind)
    {
        lock (_shutdownGate)
        {
            if (_runtimes.TryRemove(sessionId, out var runtime))
            {
                var task = DisposeRuntimeSafeAsync(runtime, reason, kind);
                _disposing[sessionId] = task;
                _ = task.ContinueWith(
                    static (_, state) =>
                    {
                        var (map, id, expected) = ((ConcurrentDictionary<string, Task>, string, Task))state!;
                        ((ICollection<KeyValuePair<string, Task>>)map).Remove(new KeyValuePair<string, Task>(id, expected));
                    },
                    (_disposing, sessionId, task),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return task;
            }

            return _disposing.TryGetValue(sessionId, out var pending) ? pending : Task.CompletedTask;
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
}
