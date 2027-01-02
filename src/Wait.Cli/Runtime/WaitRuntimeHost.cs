using System.Text;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Transport;

namespace Wait.Cli.Runtime;

/// <summary>
/// Standalone, ACP-free control plane and event receiver host for WAIT. Owns multi-session
/// lifecycle (via <see cref="SessionHostCore"/>), workspace inspection (via <see cref="WorkspaceInspector"/>),
/// turn serialization, idle-session reaping, interactive or policy-driven permission brokerage, and
/// the broadcast <see cref="RuntimeEventHub"/>.
/// Used by <c>w8 serve</c> (HTTP/SSE), <c>w8 run</c> (headless CLI), and in-process callers.
/// </summary>
public sealed partial class WaitRuntimeHost : IAsyncDisposable
{
    private readonly SessionWorkspaceFactory _workspaceFactory;
    private readonly WorkspaceInspector _inspector;
    private readonly string _defaultCwd;
    private readonly TimeSpan _idleSessionTimeout;
    private readonly TimeProvider _time;
    private readonly RuntimeEventHub _events;
    private readonly PendingPermissionBroker _permissions;
    private readonly RuntimeHostSinkBridge _sinkBridge;
    private readonly SessionHostCore _hostCore;
    private readonly Lock _shutdownGate = new();
    private readonly CancellationTokenSource _reaperCts = new();
    private readonly Task _reaperTask;
    private Task? _shutdownTask;

    public WaitRuntimeHost(
        SessionWorkspaceFactory workspaceFactory,
        string? defaultCwd = null,
        RuntimePermissionMode permissionMode = RuntimePermissionMode.Interactive,
        Func<PendingPermissionDto, CancellationToken, Task<string>>? interactivePermissionHandler = null,
        TimeSpan? idleSessionTimeout = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(workspaceFactory);
        _workspaceFactory = workspaceFactory;
        _defaultCwd = string.IsNullOrWhiteSpace(defaultCwd)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(defaultCwd);
        _inspector = new WorkspaceInspector(workspaceFactory, _defaultCwd);
        _idleSessionTimeout = idleSessionTimeout ?? TimeSpan.Zero;
        _time = timeProvider ?? workspaceFactory.Options.TimeProvider ?? TimeProvider.System;
        _events = new RuntimeEventHub();
        _permissions = new PendingPermissionBroker(permissionMode, _events, interactivePermissionHandler);
        _sinkBridge = new RuntimeHostSinkBridge(_events, _permissions);
        _hostCore = new SessionHostCore(workspaceFactory.Trace);
        _reaperTask = _idleSessionTimeout > TimeSpan.Zero
            ? Task.Run(RunIdleReaperAsync)
            : Task.CompletedTask;
    }

    public RuntimeEventHub Events => _events;

    public PendingPermissionBroker Permissions => _permissions;

    public WorkspaceInspector Inspector => _inspector;

    public HealthResponseDto GetHealth() => new()
    {
        Status = "ok",
        Version = WaitVersion.Current,
        ActiveSessions = _hostCore.Count,
        PendingPermissions = _permissions.PendingCount,
        EventSubscribers = _events.SubscriberCount,
    };

    public RuntimeModelsResponseDto ListModels(string? cwd = null) => _inspector.ListModels(cwd);

    public SessionListDto ListSessions() => new()
    {
        Sessions = _hostCore.SnapshotSessions()
            .OrderBy(static s => s.SessionId, StringComparer.Ordinal)
            .Select(BuildSnapshot)
            .ToArray(),
    };

    public SessionSnapshotDto GetSession(string sessionId)
    {
        var runtime = RequireSession(sessionId);
        return BuildSnapshot(runtime);
    }

    public async Task<SessionSnapshotDto> OpenSessionAsync(OpenSessionOptions? options = null, CancellationToken ct = default)
    {
        EnsureNotShuttingDown();
        options ??= new OpenSessionOptions();
        var cwd = _inspector.ResolveValidCwd(options.Cwd);
        var services = _workspaceFactory.Build(cwd);

        SessionRuntime runtime;
        try
        {
            runtime = await SessionRuntime.OpenAsync(
                services,
                _sinkBridge,
                cwd,
                existingSessionId: null,
                incomingMcp: (IReadOnlyList<SessionMcpServerConfig>)[],
                ct).ConfigureAwait(false);
        }
        catch (SessionException ex)
        {
            throw MapSessionError(ex);
        }
        catch (JsonRpcException ex)
        {
            throw MapJsonRpcError(ex);
        }

        try
        {
            ApplyInitialOverrides(runtime, options);
            await RegisterSessionAsync(runtime).ConfigureAwait(false);
        }
        catch
        {
            await runtime.DisposeAsync("startup_failed", "abort").ConfigureAwait(false);
            throw;
        }

        var snapshot = BuildSnapshot(runtime);
        _events.Publish(new RuntimeEvent
        {
            SessionId = runtime.SessionId,
            Type = "session_opened",
            Model = snapshot.Model,
            Mode = snapshot.Mode,
            Effort = snapshot.Effort,
            Efforts = snapshot.AvailableEfforts,
        });
        return snapshot;
    }

    public async Task<SessionSnapshotDto> LoadSessionAsync(LoadSessionOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureNotShuttingDown();

        var canonicalId = SessionStore.CanonicalizeSessionId(options.SessionId);
        if (canonicalId is null)
        {
            throw new RuntimeControlException(400, "invalid_session_id", $"Invalid session id: {options.SessionId}");
        }

        if (_hostCore.TryGet(canonicalId, out var alreadyOpen))
        {
            if (!string.IsNullOrWhiteSpace(options.Cwd))
            {
                var requestedCwd = _inspector.ResolveValidCwd(options.Cwd);
                if (!PathsEqual(requestedCwd, alreadyOpen.Cwd))
                {
                    throw new RuntimeControlException(
                        400,
                        "cwd_mismatch",
                        $"Session '{canonicalId}' belongs to '{alreadyOpen.Cwd}', not '{requestedCwd}'.");
                }
            }

            return BuildSnapshot(alreadyOpen);
        }

        var root = _workspaceFactory.ResolveSessionRoot();
        var file = SessionStore.FindSessionFile(root, canonicalId);
        if (file is null)
        {
            throw new RuntimeControlException(404, "session_not_found", $"Session not found: {options.SessionId}");
        }

        SessionFileScan.TryReadHeader(file, out var headerCwd);
        var resolvedCwd = !string.IsNullOrWhiteSpace(options.Cwd)
            ? _inspector.ResolveValidCwd(options.Cwd)
            : !string.IsNullOrWhiteSpace(headerCwd)
                ? headerCwd!
                : _defaultCwd;

        if (!string.IsNullOrWhiteSpace(options.Cwd) &&
            !string.IsNullOrWhiteSpace(headerCwd) &&
            !PathsEqual(resolvedCwd, headerCwd!))
        {
            throw new RuntimeControlException(
                400,
                "cwd_mismatch",
                $"Session '{canonicalId}' belongs to '{headerCwd}', not '{resolvedCwd}'.");
        }

        var services = _workspaceFactory.Build(resolvedCwd);
        SessionRuntime runtime;
        try
        {
            runtime = await SessionRuntime.OpenAsync(
                services,
                _sinkBridge,
                resolvedCwd,
                existingSessionId: canonicalId,
                incomingMcp: (IReadOnlyList<SessionMcpServerConfig>)[],
                ct).ConfigureAwait(false);
        }
        catch (SessionException ex)
        {
            throw MapSessionError(ex);
        }
        catch (JsonRpcException ex)
        {
            throw MapJsonRpcError(ex);
        }

        try
        {
            await RegisterSessionAsync(runtime).ConfigureAwait(false);
        }
        catch
        {
            await runtime.DisposeAsync("load_failed", "abort").ConfigureAwait(false);
            throw;
        }

        var snapshot = BuildSnapshot(runtime);
        _events.Publish(new RuntimeEvent
        {
            SessionId = runtime.SessionId,
            Type = "session_loaded",
            Title = snapshot.Title,
            Model = snapshot.Model,
            Mode = snapshot.Mode,
            Effort = snapshot.Effort,
            Efforts = snapshot.AvailableEfforts,
        });
        return snapshot;
    }

    public async Task<PromptResponseDto> PromptAsync(
        string sessionId,
        string prompt,
        IReadOnlyList<PromptImageInput>? images = null,
        CancellationToken ct = default)
    {
        EnsureNotShuttingDown();

        var decodedImages = new List<ImagePart>();
        if (images is { Count: > 0 })
        {
            foreach (var img in images)
            {
                if (!string.IsNullOrWhiteSpace(img.DataBase64))
                {
                    try
                    {
                        decodedImages.Add(new ImagePart(
                            string.IsNullOrWhiteSpace(img.MimeType) ? "image/png" : img.MimeType,
                            Convert.FromBase64String(img.DataBase64)));
                    }
                    catch (FormatException)
                    {
                        throw new RuntimeControlException(400, "invalid_image", "Image payload is not valid base64.");
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(prompt) && decodedImages.Count == 0)
        {
            throw new RuntimeControlException(400, "empty_prompt", "Prompt text or images must be provided.");
        }

        ct.ThrowIfCancellationRequested();
        var beginStatus = _hostCore.TryBeginTurn(sessionId, ct, out var runtime, out var turnCts);
        if (beginStatus == SessionHostCore.BeginTurnStatus.ShuttingDown)
        {
            throw new RuntimeControlException(503, "server_shutting_down", "Runtime host is shutting down.");
        }

        if (beginStatus == SessionHostCore.BeginTurnStatus.NotFound || runtime is null)
        {
            throw new RuntimeControlException(404, "session_not_found", $"Active session not found: {sessionId}");
        }

        if (beginStatus == SessionHostCore.BeginTurnStatus.Busy || turnCts is null)
        {
            throw new RuntimeControlException(409, "session_busy", $"Session '{sessionId}' already has an active turn.");
        }

        var turnGateAcquired = false;
        Task? disconnected = null;
        try
        {
            _events.Publish(new RuntimeEvent
            {
                SessionId = sessionId,
                Type = "turn_started",
                Model = runtime.ModelId,
                Mode = runtime.ModeId,
            });

            // Only the accepted prompt owns this runtime. Start bounded disposal even if
            // the tool ignores cancellation. Disarm before publishing a terminal event:
            // an SSE client may close as soon as it reads that event.
            SessionRuntime.TurnExecutionResult turnResult;
            await using (ct.Register(() =>
            {
                var (removed, _, disposeTask) = _hostCore.StartDisposing(
                    sessionId,
                    reason: "client_disconnect",
                    kind: "close",
                    expectedRuntime: runtime,
                    beforeDispose: _ => _permissions.CancelForSession(sessionId));
                if (removed)
                {
                    disconnected = CompleteClosedSessionAsync(sessionId, disposeTask);
                }
            }))
            {
                await runtime.AcquireTurnGateAsync(turnCts.Token).ConfigureAwait(false);
                turnGateAcquired = true;
                turnResult = await runtime.ExecuteTurnDetailedAsync(prompt, decodedImages, turnCts.Token).ConfigureAwait(false);
            }

            var response = new PromptResponseDto
            {
                SessionId = sessionId,
                StopReason = turnResult.StopReason,
                Text = turnResult.Text,
                Model = runtime.ModelId,
                UsedTokens = runtime.LastAssistantUsage?.TotalTokens,
                ContextWindow = runtime.Model?.ContextWindow,
                ToolCalls = turnResult.ToolCalls,
            };

            _events.Publish(new RuntimeEvent
            {
                SessionId = sessionId,
                Type = "turn_completed",
                StopReason = turnResult.StopReason,
                Model = runtime.ModelId,
                UsedTokens = response.UsedTokens,
                ContextWindow = response.ContextWindow,
            });

            return response;
        }
        catch (OperationCanceledException ex) when (turnCts.IsCancellationRequested || ex is PermissionCancelledException)
        {
            _events.Publish(new RuntimeEvent
            {
                SessionId = sessionId,
                Type = "turn_completed",
                StopReason = "cancelled",
                Model = runtime.ModelId,
            });
            return new PromptResponseDto
            {
                SessionId = sessionId,
                StopReason = "cancelled",
                Text = runtime.GetActiveTurnText(),
                Model = runtime.ModelId,
                UsedTokens = runtime.LastAssistantUsage?.TotalTokens,
                ContextWindow = runtime.Model?.ContextWindow,
                ToolCalls = runtime.ActiveTurnToolCalls,
            };
        }
        catch (MissingApiKeyException ex)
        {
            var mapped = new RuntimeControlException(401, "missing_api_key", $"No API key found for {ex.ProviderName}.", ex);
            PublishTurnFailed(sessionId, mapped);
            throw mapped;
        }
        catch (ProviderRequestException ex)
        {
            var mapped = new RuntimeControlException(502, "provider_error", ex.Message, ex);
            PublishTurnFailed(sessionId, mapped);
            throw mapped;
        }
        catch (SessionException ex)
        {
            var mapped = MapSessionError(ex);
            PublishTurnFailed(sessionId, mapped);
            throw mapped;
        }
        catch (JsonRpcException ex)
        {
            var mapped = MapJsonRpcError(ex);
            PublishTurnFailed(sessionId, mapped);
            throw mapped;
        }
        catch (Exception ex) when (ex is not RuntimeControlException)
        {
            var mapped = new RuntimeControlException(500, "internal_error", ex.Message, ex);
            PublishTurnFailed(sessionId, mapped);
            throw mapped;
        }
        finally
        {
            if (turnGateAcquired)
            {
                runtime.ReleaseTurnGate();
            }

            runtime.EndTurn(turnCts);
            if (disconnected is not null)
            {
                await disconnected.ConfigureAwait(false);
            }
        }
    }

    public bool CancelTurn(string sessionId)
    {
        if (!_hostCore.TryGet(sessionId, out var runtime))
        {
            return false;
        }

        _permissions.CancelForSession(sessionId);
        runtime.CancelActiveTurn();
        return true;
    }

    public SessionSnapshotDto SetMode(string sessionId, string mode)
    {
        var runtime = RequireSession(sessionId);
        if (!runtime.TrySetMode(mode))
        {
            throw new RuntimeControlException(400, "invalid_mode", $"Unsupported mode '{mode}'. Use 'full' or 'ask'.");
        }

        _events.Publish(new RuntimeEvent
        {
            SessionId = sessionId,
            Type = "mode",
            Mode = mode,
        });
        return BuildSnapshot(runtime);
    }

    public SessionSnapshotDto SetModel(string sessionId, string model)
    {
        var runtime = RequireSession(sessionId);
        var result = runtime.TrySetModelForRequest(model);
        switch (result)
        {
            case SessionRuntime.ModelSetResult.UnknownModel:
                throw new RuntimeControlException(400, "unknown_model", $"Unknown model: {model}");
            case SessionRuntime.ModelSetResult.Busy:
                throw new RuntimeControlException(409, "session_busy", $"Session '{sessionId}' is busy.");
        }

        var snapshot = BuildSnapshot(runtime);
        _events.Publish(new RuntimeEvent
        {
            SessionId = sessionId,
            Type = "config_options",
            Model = snapshot.Model,
            Effort = snapshot.Effort,
            Efforts = snapshot.AvailableEfforts,
        });
        return snapshot;
    }

    public SessionSnapshotDto SetEffort(string sessionId, string effort)
    {
        var runtime = RequireSession(sessionId);
        var result = runtime.TrySetConfigOptionForRequest(SessionRuntime.EffortConfigId, effort);
        switch (result)
        {
            case SessionRuntime.ConfigOptionSetResult.Busy:
                throw new RuntimeControlException(409, "session_busy", $"Session '{sessionId}' is busy.");
            case SessionRuntime.ConfigOptionSetResult.InvalidValue:
            case SessionRuntime.ConfigOptionSetResult.UnknownOption:
                throw new RuntimeControlException(400, "invalid_effort", $"Invalid effort '{effort}' for current model.");
        }

        var snapshot = BuildSnapshot(runtime);
        _events.Publish(new RuntimeEvent
        {
            SessionId = sessionId,
            Type = "config_options",
            Model = snapshot.Model,
            Effort = snapshot.Effort,
            Efforts = snapshot.AvailableEfforts,
        });
        return snapshot;
    }

    public bool ResolvePermission(string sessionId, string requestId, string decision)
    {
        if (!PendingPermissionBroker.IsValidDecision(decision))
        {
            throw new RuntimeControlException(
                400,
                "invalid_decision",
                $"Invalid decision '{decision}'. Expected allow_once, allow_always, reject_once, reject_always, or cancelled.");
        }

        return _permissions.TryResolve(sessionId, requestId, decision);
    }

    public async Task<bool> CloseSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var canonicalId = SessionStore.CanonicalizeSessionId(sessionId) ?? sessionId;
        var (removed, _, disposeTask) = _hostCore.StartDisposing(
            canonicalId,
            reason: "session_close",
            kind: "close",
            beforeDispose: _ => _permissions.CancelForSession(canonicalId));
        if (!removed)
        {
            await disposeTask.ConfigureAwait(false);
            return false;
        }

        await CompleteClosedSessionAsync(canonicalId, disposeTask).ConfigureAwait(false);
        return true;
    }

    private async Task CompleteClosedSessionAsync(string sessionId, Task disposeTask)
    {
        await disposeTask.ConfigureAwait(false);
        _events.Publish(new RuntimeEvent
        {
            SessionId = sessionId,
            Type = "session_closed",
        });
    }

    public async Task<bool> DeleteSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var canonicalId = SessionStore.CanonicalizeSessionId(sessionId);
        if (canonicalId is null)
        {
            throw new RuntimeControlException(400, "invalid_session_id", $"Invalid session id: {sessionId}");
        }

        var root = _workspaceFactory.ResolveSessionRoot();
        var existingFile = SessionStore.FindSessionFile(root, canonicalId);
        if (existingFile is not null)
        {
            canonicalId = Path.GetFileNameWithoutExtension(existingFile);
        }

        var (_, removedRuntime, disposeTask) = _hostCore.StartDisposing(
            canonicalId,
            reason: "session_delete",
            kind: "delete",
            beforeDispose: _ => _permissions.CancelForSession(canonicalId));
        string? filePath = removedRuntime?.FilePath;
        await disposeTask.ConfigureAwait(false);

        filePath ??= SessionStore.FindSessionFile(root, canonicalId);
        if (filePath is null)
        {
            return false;
        }

        canonicalId = Path.GetFileNameWithoutExtension(filePath);
        if (!SessionLock.TryAcquire(canonicalId, root, out var deleteLock) || deleteLock is null)
        {
            throw new RuntimeControlException(409, "session_busy", $"Session '{canonicalId}' is locked by another process.");
        }

        try
        {
            SessionStore.DeleteSessionFile(root, canonicalId);
        }
        finally
        {
            deleteLock.Release();
        }

        _events.Publish(new RuntimeEvent
        {
            SessionId = canonicalId,
            Type = "session_deleted",
        });
        return true;
    }

    public Task ShutdownAsync(TimeSpan timeout)
    {
        lock (_shutdownGate)
        {
            if (_shutdownTask is not null)
            {
                return _shutdownTask;
            }

            _shutdownTask = ShutdownCoreAsync(timeout);
            return _shutdownTask;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync(TimeSpan.FromMilliseconds(RuntimeConfig.DefaultShutdownTimeoutMs)).ConfigureAwait(false);
    }

    private async Task ShutdownCoreAsync(TimeSpan timeout)
    {
        try
        {
            _reaperCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _permissions.CancelAll();

        if (_hostCore.BeginShutdown(out var liveRuntimes, out var pendingDisposals))
        {
            var tasks = new List<Task>(liveRuntimes.Length + pendingDisposals.Length);
            foreach (var runtime in liveRuntimes)
            {
                tasks.Add(_hostCore.DisposeSafeAsync(runtime, "host_shutdown", "shutdown"));
            }

            tasks.AddRange(pendingDisposals);
            if (tasks.Count > 0)
            {
                try
                {
                    await Task.WhenAll(tasks).WaitAsync(timeout).ConfigureAwait(false);
                }
                catch
                {
                    // Bounded shutdown: do not hang indefinitely.
                }
            }
        }

        try
        {
            await _reaperTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
        }

        _reaperCts.Dispose();
        _events.CompleteAll();
    }

    private async Task RunIdleReaperAsync()
    {
        var interval = _idleSessionTimeout < TimeSpan.FromSeconds(10)
            ? TimeSpan.FromMilliseconds(Math.Max(100, (int)_idleSessionTimeout.TotalMilliseconds / 2))
            : TimeSpan.FromSeconds(10);

        while (!_reaperCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, _time, _reaperCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var now = _time.GetUtcNow();
            foreach (var runtime in _hostCore.SnapshotSessions())
            {
                var (reaped, disposeTask) = _hostCore.TryStartReapingIdle(
                    runtime.SessionId,
                    now,
                    _idleSessionTimeout,
                    _ => _permissions.CancelForSession(runtime.SessionId));
                if (reaped)
                {
                    await CompleteClosedSessionAsync(runtime.SessionId, disposeTask).ConfigureAwait(false);
                }
            }
        }
    }

    private Task RegisterSessionAsync(SessionRuntime runtime) =>
        _hostCore.RegisterAsync(
            runtime,
            displacedReason: "replaced",
            displacedKind: "close",
            static () => new RuntimeControlException(503, "shutting_down", "Host is shutting down."));

    private static void ApplyInitialOverrides(SessionRuntime runtime, OpenSessionOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Mode) && !runtime.TrySetMode(options.Mode))
        {
            throw new RuntimeControlException(400, "invalid_mode", $"Unsupported mode '{options.Mode}'.");
        }

        if (!string.IsNullOrWhiteSpace(options.Model))
        {
            var result = runtime.TrySetModelForRequest(options.Model);
            if (result == SessionRuntime.ModelSetResult.UnknownModel)
            {
                throw new RuntimeControlException(400, "unknown_model", $"Unknown model: {options.Model}");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.Effort))
        {
            var result = runtime.TrySetConfigOptionForRequest(SessionRuntime.EffortConfigId, options.Effort);
            if (result != SessionRuntime.ConfigOptionSetResult.Ok)
            {
                throw new RuntimeControlException(400, "invalid_effort", $"Invalid effort '{options.Effort}'.");
            }
        }
    }

    private SessionRuntime RequireSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_hostCore.TryGet(sessionId, out var runtime))
        {
            throw new RuntimeControlException(404, "session_not_found", $"Active session not found: {sessionId}");
        }

        return runtime;
    }

    private void EnsureNotShuttingDown()
    {
        if (_hostCore.IsShuttingDown)
        {
            throw new RuntimeControlException(503, "shutting_down", "Host is shutting down.");
        }
    }

    private void PublishTurnFailed(string sessionId, RuntimeControlException mapped)
    {
        _events.Publish(new RuntimeEvent
        {
            SessionId = sessionId,
            Type = "turn_failed",
            Reason = mapped.Code,
            Error = mapped.Message,
        });
    }

    private static RuntimeControlException MapSessionError(SessionException ex) => ex.Kind switch
    {
        SessionErrorKind.SessionNotFound => new RuntimeControlException(404, "session_not_found", ex.Message, ex),
        SessionErrorKind.SessionBusy => new RuntimeControlException(409, "session_busy", ex.Message, ex),
        SessionErrorKind.NoModelSelected => new RuntimeControlException(400, "no_model_selected", ex.Message, ex),
        SessionErrorKind.UnknownModel => new RuntimeControlException(400, "unknown_model", ex.Message, ex),
        SessionErrorKind.InvalidArgument => new RuntimeControlException(400, "invalid_params", ex.Message, ex),
        SessionErrorKind.ProviderFailed => new RuntimeControlException(502, "provider_error", ex.Message, ex),
        _ => new RuntimeControlException(502, "runtime_error", ex.Message, ex),
    };

    private SessionSnapshotDto BuildSnapshot(SessionRuntime runtime) => new()
    {
        SessionId = runtime.SessionId,
        Cwd = runtime.Cwd,
        Title = runtime.Title,
        Model = runtime.ModelId,
        Mode = runtime.ModeId,
        Effort = runtime.Effort,
        AvailableEfforts = runtime.Model?.ThinkingEfforts ?? [],
        Busy = runtime.IsTurnActive,
        UsedTokens = runtime.LastAssistantUsage?.TotalTokens,
        ContextWindow = runtime.Model?.ContextWindow,
        PendingPermissions = _permissions.ListForSession(runtime.SessionId),
    };

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
            var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
            return string.Equals(
                a,
                b,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static RuntimeControlException MapJsonRpcError(JsonRpcException ex) => ex.Code switch
    {
        -32003 => new RuntimeControlException(409, "session_busy", ex.Message, ex),
        -32602 => new RuntimeControlException(400, "invalid_params", ex.Message, ex),
        _ => new RuntimeControlException(502, "runtime_error", ex.Message, ex),
    };

    /// <summary>
    /// Bridges <see cref="SessionRuntime"/>'s existing <see cref="ISessionHostSink"/> callbacks onto
    /// the standalone <see cref="RuntimeEventHub"/> and <see cref="PendingPermissionBroker"/> without
    /// involving <see cref="JsonRpcPeer"/> or ACP NDJSON framing.
    /// </summary>
    private sealed class RuntimeHostSinkBridge(
        RuntimeEventHub events,
        PendingPermissionBroker permissions) : ISessionHostSink, IToolProgressHost, ISessionRunEventSink
    {
        public ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct)
        {
            switch (update.SessionUpdate)
            {
                case "agent_message_chunk":
                    if (update.Content?.Text is { Length: > 0 } text)
                    {
                        events.Publish(new RuntimeEvent
                        {
                            SessionId = sessionId,
                            Type = "text_delta",
                            Text = text,
                        });
                    }

                    break;

                case "agent_thought_chunk":
                    if (update.Content?.Text is { Length: > 0 } thought)
                    {
                        events.Publish(new RuntimeEvent
                        {
                            SessionId = sessionId,
                            Type = "thought_delta",
                            Text = thought,
                        });
                    }

                    break;

                case "usage_update":
                    events.Publish(new RuntimeEvent
                    {
                        SessionId = sessionId,
                        Type = "usage",
                        UsedTokens = update.Used,
                        ContextWindow = update.Size,
                    });
                    break;

                case "session_info_update":
                    if (!string.IsNullOrEmpty(update.Title))
                    {
                        events.Publish(new RuntimeEvent
                        {
                            SessionId = sessionId,
                            Type = "title",
                            Title = update.Title,
                        });
                    }

                    break;

                case "current_mode_update":
                    if (!string.IsNullOrEmpty(update.CurrentModeId))
                    {
                        events.Publish(new RuntimeEvent
                        {
                            SessionId = sessionId,
                            Type = "mode",
                            Mode = update.CurrentModeId,
                        });
                    }

                    break;

                case "compaction_update":
                case "compaction_summary_chunk":
                    events.Publish(new RuntimeEvent
                    {
                        SessionId = sessionId,
                        Type = "compaction",
                        Status = update.Status,
                        CompactionId = update.CompactionId,
                        Summary = update.Summary is { Count: > 0 }
                            ? string.Join("\n", update.Summary.Select(static s => s.Text))
                            : update.Content?.Text,
                        Error = update.Error,
                    });
                    break;

                case "config_option_update":
                {
                    var effortOpt = update.ConfigOptions?.FirstOrDefault(
                        static o => string.Equals(o.Id, SessionRuntime.EffortConfigId, StringComparison.OrdinalIgnoreCase));
                    events.Publish(new RuntimeEvent
                    {
                        SessionId = sessionId,
                        Type = "config_options",
                        Effort = effortOpt?.CurrentValue,
                        Efforts = effortOpt?.Options.Select(static o => o.Value).ToArray(),
                    });
                    break;
                }
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask SendToolUpdateAsync(string sessionId, ToolUpdate update, CancellationToken ct)
        {
            events.Publish(ToRuntimeEvent(sessionId, update));
            return ValueTask.CompletedTask;
        }

        private static readonly IReadOnlyList<string> ApprovalOptions =
            ["allow_once", "allow_always", "reject_once", "reject_always"];

        public void PublishRunEvent(string sessionId, string eventType, RunSnapshot snapshot)
        {
            var summary = snapshot.State == RunState.Completed && snapshot.Summary is { Length: > 0 } text
                ? (text.Length > 2048 ? SessionFormat.SafePrefix(text, 2048) + "…" : text)
                : null;
            events.Publish(new RuntimeEvent
            {
                SessionId = sessionId,
                Type = eventType,
                RunId = snapshot.RunId,
                BatchId = snapshot.BatchId,
                TurnId = snapshot.TurnId,
                Name = snapshot.Name,
                Agent = snapshot.Agent,
                Status = snapshot.Status,
                Revision = snapshot.Revision,
                Stage = snapshot.Progress,
                Text = eventType == "run_finished" ? summary : null,
                Error = snapshot.Error,
                Reason = snapshot.Reason,
                InputTokens = snapshot.InputTokens,
                OutputTokens = snapshot.OutputTokens,
            });
        }

        public async Task<PermissionChoice> RequestPermissionAsync(ToolApprovalRequest request, CancellationToken ct)
        {
            var call = request.Call;
            var summary = BuildApprovalSummary(request);
            var decision = await permissions.RequestAsync(
                request.SessionId, call.CallId, call.Title, call.Kind, summary, ApprovalOptions, ct).ConfigureAwait(false);
            return decision switch
            {
                "allow_once" => PermissionChoice.AllowOnce,
                "allow_always" => PermissionChoice.AllowAlways,
                "reject_once" => PermissionChoice.RejectOnce,
                "reject_always" => PermissionChoice.RejectAlways,
                _ => PermissionChoice.Cancelled,
            };
        }

        private static string? BuildApprovalSummary(ToolApprovalRequest request)
        {
            var parts = new List<string>(3);
            if (request.SessionOnly)
            {
                parts.Add("session-only approval");
            }

            if (request.Call.Locations is { Count: > 0 } locations)
            {
                var first = locations[0];
                parts.Add(first.Line is { } line ? $"{first.Path}:{line}" : first.Path);
            }

            if (request.Diffs is { Count: > 0 } diffs)
            {
                parts.Add(diffs.Count == 1 ? $"1 file diff ({diffs[0].Path})" : $"{diffs.Count} file diffs");
            }

            return parts.Count > 0 ? string.Join(" · ", parts) : null;
        }
    }

    internal static RuntimeEvent ToRuntimeEvent(string sessionId, ToolUpdate update)
    {
        string[]? locations = null;
        if (update.Locations is { Count: > 0 } source)
        {
            locations = new string[source.Count];
            for (var i = 0; i < source.Count; i++)
            {
                var location = source[i];
                locations[i] = location.Line is { } line ? $"{location.Path}:{line}" : location.Path;
            }
        }

        return new RuntimeEvent
        {
            SessionId = sessionId,
            Type = update.EventType,
            ToolCallId = update.ToolCallId,
            Title = update.Title ?? update.Started?.Title,
            Kind = update.Started?.Kind,
            Status = update.Status,
            Text = update.Result?.Output,
            Locations = locations,
            Stage = update.Progress?.Stage,
            ElapsedMs = update.Progress?.ElapsedMs,
            Lines = update.Progress?.Lines,
            Bytes = update.Progress?.Bytes,
            Preview = update.Progress?.Preview,
        };
    }
}
