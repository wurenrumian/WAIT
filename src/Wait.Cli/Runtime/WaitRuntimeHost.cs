using System.Collections.Concurrent;
using System.Text;
using Wait.Cli.Config;
using Wait.Cli.Protocol;
using Wait.Cli.Session;
using Wait.Cli.Transport;

namespace Wait.Cli.Runtime;

/// <summary>
/// Standalone, ACP-free control plane and event receiver host for WAIT. Owns multi-session
/// lifecycle, workspace service snapshots, turn serialization, idle-session reaping, interactive
/// or policy-driven permission brokerage, and the broadcast <see cref="RuntimeEventHub"/>.
/// Used by <c>w8 serve</c> (HTTP/SSE), <c>w8 run</c> (headless CLI), and in-process callers.
/// </summary>
public sealed partial class WaitRuntimeHost : IAsyncDisposable
{
    private readonly SessionWorkspaceFactory _workspaceFactory;
    private readonly string _defaultCwd;
    private readonly TimeSpan _idleSessionTimeout;
    private readonly TimeProvider _time;
    private readonly RuntimeEventHub _events;
    private readonly PendingPermissionBroker _permissions;
    private readonly RuntimeHostSinkBridge _sinkBridge;
    private readonly ConcurrentDictionary<string, SessionRuntime> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _disposing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TurnCapture> _turnCaptures = new(StringComparer.Ordinal);
    private readonly Lock _shutdownGate = new();
    private readonly CancellationTokenSource _reaperCts = new();
    private readonly Task _reaperTask;
    private bool _shuttingDown;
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
        _idleSessionTimeout = idleSessionTimeout ?? TimeSpan.Zero;
        _time = timeProvider ?? workspaceFactory.Options.TimeProvider ?? TimeProvider.System;
        _events = new RuntimeEventHub();
        _permissions = new PendingPermissionBroker(permissionMode, _events, interactivePermissionHandler);
        _sinkBridge = new RuntimeHostSinkBridge(_events, _permissions, _turnCaptures);
        _reaperTask = _idleSessionTimeout > TimeSpan.Zero
            ? Task.Run(RunIdleReaperAsync)
            : Task.CompletedTask;
    }

    public RuntimeEventHub Events => _events;

    public PendingPermissionBroker Permissions => _permissions;

    public HealthResponseDto GetHealth() => new()
    {
        Status = "ok",
        Version = _workspaceFactory.Dialect.AdvertisedVersion,
        ActiveSessions = _sessions.Count,
        PendingPermissions = _permissions.PendingCount,
        EventSubscribers = _events.SubscriberCount,
    };

    public RuntimeModelsResponseDto ListModels(string? cwd = null)
    {
        var services = _workspaceFactory.Build(cwd ?? _defaultCwd);
        var models = new List<RuntimeModelDto>(services.Catalog.Models.Count);
        foreach (var m in services.Catalog.Models)
        {
            models.Add(new RuntimeModelDto
            {
                Id = m.Id,
                Provider = m.Provider,
                Api = m.Api,
                Name = m.Name,
                ContextWindow = m.ContextWindow,
                MaxOutput = m.MaxOutput,
                Vision = m.Vision,
                Reasoning = m.Reasoning,
                ToolCall = m.ToolCall,
                Efforts = m.ThinkingEfforts,
            });
        }

        return new RuntimeModelsResponseDto
        {
            DefaultModelId = services.Catalog.DefaultModelId,
            Models = models,
        };
    }

    public SessionListDto ListSessions() => new()
    {
        Sessions = _sessions.Values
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
        var cwd = ResolveValidCwd(options.Cwd);
        var services = _workspaceFactory.Build(cwd);

        SessionRuntime runtime;
        try
        {
            runtime = await SessionRuntime.OpenAsync(
                services,
                _sinkBridge,
                cwd,
                existingSessionId: null,
                incomingMcp: [],
                ct).ConfigureAwait(false);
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

        if (string.IsNullOrWhiteSpace(options.SessionId) || !SessionStore.IsValidSessionId(options.SessionId))
        {
            throw new RuntimeControlException(400, "invalid_session_id", $"Invalid session id: {options.SessionId}");
        }

        if (_sessions.TryGetValue(options.SessionId, out var alreadyOpen))
        {
            return BuildSnapshot(alreadyOpen);
        }

        var root = _workspaceFactory.ResolveSessionRoot();
        var file = SessionStore.FindSessionFile(root, options.SessionId);
        if (file is null)
        {
            throw new RuntimeControlException(404, "session_not_found", $"Session not found: {options.SessionId}");
        }

        SessionFileScan.TryReadHeader(file, out var headerCwd);
        var resolvedCwd = !string.IsNullOrWhiteSpace(options.Cwd)
            ? ResolveValidCwd(options.Cwd)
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
                $"Session '{options.SessionId}' belongs to '{headerCwd}', not '{resolvedCwd}'.");
        }

        var services = _workspaceFactory.Build(resolvedCwd);
        SessionRuntime runtime;
        try
        {
            runtime = await SessionRuntime.OpenAsync(
                services,
                _sinkBridge,
                resolvedCwd,
                existingSessionId: options.SessionId,
                incomingMcp: [],
                ct).ConfigureAwait(false);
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
        var runtime = RequireSession(sessionId);

        var blocks = new List<AcpContentBlock>();
        if (!string.IsNullOrEmpty(prompt))
        {
            blocks.Add(new AcpContentBlock("text", Text: prompt));
        }

        if (images is { Count: > 0 })
        {
            foreach (var img in images)
            {
                if (!string.IsNullOrWhiteSpace(img.DataBase64))
                {
                    blocks.Add(new AcpContentBlock(
                        "image",
                        Data: img.DataBase64,
                        MimeType: string.IsNullOrWhiteSpace(img.MimeType) ? "image/png" : img.MimeType));
                }
            }
        }

        if (blocks.Count == 0)
        {
            throw new RuntimeControlException(400, "empty_prompt", "Prompt text or images must be provided.");
        }

        if (!runtime.TryBeginTurn(ct, out var turnCts))
        {
            throw new RuntimeControlException(409, "session_busy", $"Session '{sessionId}' already has an active turn.");
        }

        var capture = new TurnCapture();
        _turnCaptures[sessionId] = capture;
        var turnGateAcquired = false;
        try
        {
            _events.Publish(new RuntimeEvent
            {
                SessionId = sessionId,
                Type = "turn_started",
                Model = runtime.ModelId,
                Mode = runtime.ModeId,
            });

            await runtime.AcquireTurnGateAsync(turnCts.Token).ConfigureAwait(false);
            turnGateAcquired = true;

            var stopReason = await runtime.ExecuteTurnAsync(blocks, turnCts.Token).ConfigureAwait(false);
            var response = new PromptResponseDto
            {
                SessionId = sessionId,
                StopReason = stopReason,
                Text = capture.GetText(),
                Model = runtime.ModelId,
                UsedTokens = runtime.LastAssistantUsage?.TotalTokens,
                ContextWindow = runtime.Model?.ContextWindow,
                ToolCalls = capture.ToolCallCount,
            };

            _events.Publish(new RuntimeEvent
            {
                SessionId = sessionId,
                Type = "turn_completed",
                StopReason = stopReason,
                Model = runtime.ModelId,
                UsedTokens = response.UsedTokens,
                ContextWindow = response.ContextWindow,
            });

            return response;
        }
        catch (OperationCanceledException) when (turnCts.IsCancellationRequested)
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
                Text = capture.GetText(),
                Model = runtime.ModelId,
                UsedTokens = runtime.LastAssistantUsage?.TotalTokens,
                ContextWindow = runtime.Model?.ContextWindow,
                ToolCalls = capture.ToolCallCount,
            };
        }
        catch (JsonRpcException ex)
        {
            var mapped = MapJsonRpcError(ex);
            _events.Publish(new RuntimeEvent
            {
                SessionId = sessionId,
                Type = "turn_failed",
                Error = mapped.Message,
            });
            throw mapped;
        }
        catch (Exception ex) when (ex is not RuntimeControlException)
        {
            _events.Publish(new RuntimeEvent
            {
                SessionId = sessionId,
                Type = "turn_failed",
                Error = ex.Message,
            });
            throw new RuntimeControlException(500, "internal_error", ex.Message, ex);
        }
        finally
        {
            _turnCaptures.TryRemove(sessionId, out _);
            _permissions.CancelForSession(sessionId);
            if (turnGateAcquired)
            {
                runtime.ReleaseTurnGate();
            }

            runtime.EndTurn(turnCts);
        }
    }

    public bool CancelTurn(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var runtime))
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
        if (!_sessions.TryRemove(sessionId, out var runtime))
        {
            return false;
        }

        _permissions.CancelForSession(sessionId);
        await DisposeRuntimeTrackedAsync(sessionId, runtime, "session_close", "close").ConfigureAwait(false);
        _events.Publish(new RuntimeEvent
        {
            SessionId = sessionId,
            Type = "session_closed",
        });
        return true;
    }

    public async Task<bool> DeleteSessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !SessionStore.IsValidSessionId(sessionId))
        {
            throw new RuntimeControlException(400, "invalid_session_id", $"Invalid session id: {sessionId}");
        }

        string? filePath = null;
        if (_sessions.TryRemove(sessionId, out var runtime))
        {
            filePath = runtime.FilePath;
            _permissions.CancelForSession(sessionId);
            await DisposeRuntimeTrackedAsync(sessionId, runtime, "session_delete", "delete").ConfigureAwait(false);
        }

        var root = _workspaceFactory.ResolveSessionRoot();
        filePath ??= SessionStore.FindSessionFile(root, sessionId);
        if (filePath is null)
        {
            return false;
        }

        var canonicalId = Path.GetFileNameWithoutExtension(filePath);
        if (!SessionLock.TryAcquire(canonicalId, root, out var deleteLock) || deleteLock is null)
        {
            throw new RuntimeControlException(409, "session_busy", $"Session '{sessionId}' is locked by another process.");
        }

        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        finally
        {
            deleteLock.Release();
        }

        _events.Publish(new RuntimeEvent
        {
            SessionId = sessionId,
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

            _shuttingDown = true;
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

        var tasks = new List<Task>();
        foreach (var (id, runtime) in _sessions)
        {
            if (_sessions.TryRemove(id, out _))
            {
                tasks.Add(DisposeRuntimeTrackedAsync(id, runtime, "host_shutdown", "shutdown"));
            }
        }

        foreach (var (_, pending) in _disposing)
        {
            tasks.Add(pending);
        }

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
            foreach (var (id, runtime) in _sessions)
            {
                if (runtime.IsTurnActive)
                {
                    continue;
                }

                if (now - runtime.LastActivityAt >= _idleSessionTimeout)
                {
                    await CloseSessionAsync(id, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

    private Task RegisterSessionAsync(SessionRuntime runtime)
    {
        lock (_shutdownGate)
        {
            if (_shuttingDown)
            {
                throw new RuntimeControlException(503, "shutting_down", "Host is shutting down.");
            }

            _sessions[runtime.SessionId] = runtime;
        }

        return Task.CompletedTask;
    }

    private Task DisposeRuntimeTrackedAsync(string sessionId, SessionRuntime runtime, string reason, string kind)
    {
        var disposeTask = runtime.DisposeAsync(reason, kind).AsTask();
        _disposing[sessionId] = disposeTask;
        _ = disposeTask.ContinueWith(
            static (t, state) =>
            {
                var (map, id, task) = ((ConcurrentDictionary<string, Task>, string, Task))state!;
                map.TryRemove(new KeyValuePair<string, Task>(id, task));
            },
            (_disposing, sessionId, disposeTask),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return disposeTask;
    }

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
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var runtime))
        {
            throw new RuntimeControlException(404, "session_not_found", $"Active session not found: {sessionId}");
        }

        return runtime;
    }

    private void EnsureNotShuttingDown()
    {
        lock (_shutdownGate)
        {
            if (_shuttingDown)
            {
                throw new RuntimeControlException(503, "shutting_down", "Host is shutting down.");
            }
        }
    }

    private string ResolveValidCwd(string? cwd)
    {
        var candidate = string.IsNullOrWhiteSpace(cwd) ? _defaultCwd : cwd.Trim();
        try
        {
            var full = Path.GetFullPath(candidate);
            if (!Directory.Exists(full))
            {
                throw new RuntimeControlException(400, "invalid_cwd", $"Working directory does not exist: {full}");
            }

            return full;
        }
        catch (RuntimeControlException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new RuntimeControlException(400, "invalid_cwd", $"Invalid working directory '{candidate}': {ex.Message}", ex);
        }
    }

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
        -32001 or -32002 => new RuntimeControlException(404, "session_not_found", ex.Message, ex),
        -32003 => new RuntimeControlException(409, "session_busy", ex.Message, ex),
        -32602 => new RuntimeControlException(400, "invalid_params", ex.Message, ex),
        _ => new RuntimeControlException(502, "runtime_error", ex.Message, ex),
    };

    private sealed class TurnCapture
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _text = new();
        private int _toolCalls;

        public int ToolCallCount => Volatile.Read(ref _toolCalls);

        public void AppendText(string delta)
        {
            lock (_gate)
            {
                _text.Append(delta);
            }
        }

        public void IncrementToolCalls() => Interlocked.Increment(ref _toolCalls);

        public string GetText()
        {
            lock (_gate)
            {
                return _text.ToString();
            }
        }
    }

    /// <summary>
    /// Bridges <see cref="SessionRuntime"/>'s existing <see cref="ISessionHostSink"/> callbacks onto
    /// the standalone <see cref="RuntimeEventHub"/> and <see cref="PendingPermissionBroker"/> without
    /// involving <see cref="JsonRpcPeer"/> or ACP NDJSON framing.
    /// </summary>
    private sealed class RuntimeHostSinkBridge(
        RuntimeEventHub events,
        PendingPermissionBroker permissions,
        ConcurrentDictionary<string, TurnCapture> captures) : ISessionHostSink
    {
        public ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct)
        {
            switch (update.SessionUpdate)
            {
                case "agent_message_chunk":
                    if (update.Content?.Text is { Length: > 0 } text)
                    {
                        if (captures.TryGetValue(sessionId, out var capture))
                        {
                            capture.AppendText(text);
                        }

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

        public ValueTask SendToolUpdateAsync(string sessionId, AcpToolCallUpdate update, CancellationToken ct)
        {
            if (string.Equals(update.SessionUpdate, "tool_call", StringComparison.Ordinal) &&
                captures.TryGetValue(sessionId, out var capture))
            {
                capture.IncrementToolCalls();
            }

            string? text = null;
            if (update.Content is { Count: > 0 })
            {
                var texts = update.Content
                    .Where(static item => item.Content is { Type: "text", Text: not null })
                    .Select(static item => item.Content!.Text!)
                    .ToArray();
                if (texts.Length > 0)
                {
                    text = string.Join("\n", texts);
                }
            }

            events.Publish(new RuntimeEvent
            {
                SessionId = sessionId,
                Type = update.SessionUpdate,
                ToolCallId = update.ToolCallId,
                Title = update.Title,
                Kind = update.Kind,
                Status = update.Status,
                Text = text,
                Locations = update.Locations?.Select(static l => l.Line is { } line ? $"{l.Path}:{line}" : l.Path).ToArray(),
            });
            return ValueTask.CompletedTask;
        }

        public async Task<RequestPermissionResponse> RequestPermissionAsync(RequestPermissionParams request, CancellationToken ct)
        {
            string? summary = null;
            if (request.ToolCall.Content is { Count: > 0 })
            {
                summary = string.Join(
                    "\n",
                    request.ToolCall.Content
                        .Where(static item => item.Content is { Type: "text", Text: not null })
                        .Select(static item => item.Content!.Text!));
                if (summary.Length > 2000)
                {
                    summary = summary[..2000] + "...";
                }
            }

            var options = request.Options.Select(static o => o.OptionId).ToArray();
            var decision = await permissions.RequestAsync(
                request.SessionId,
                request.ToolCall.ToolCallId,
                request.ToolCall.Title,
                request.ToolCall.Kind,
                string.IsNullOrWhiteSpace(summary) ? null : summary,
                options,
                ct).ConfigureAwait(false);

            return string.Equals(decision, "cancelled", StringComparison.OrdinalIgnoreCase)
                ? new RequestPermissionResponse(new AcpPermissionOutcome("cancelled", null))
                : new RequestPermissionResponse(new AcpPermissionOutcome("selected", decision));
        }
    }
}
