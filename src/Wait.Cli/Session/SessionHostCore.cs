using System.Collections.Concurrent;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>
/// Shared, protocol-agnostic multi-session registry and single-flight disposal coordinator used by
/// both <see cref="SessionManager"/> (ACP) and <see cref="Wait.Cli.Runtime.WaitRuntimeHost"/> (HTTP/SSE).
/// Guarantees atomic registration, single-flight close/delete tracking, race-free idle reaping, and
/// complete shutdown drainage without leaking live or in-flight-disposing runtimes.
/// </summary>
internal sealed class SessionHostCore(TraceLogger trace)
{
    private readonly TraceLogger _trace = trace;
    private readonly ConcurrentDictionary<string, SessionRuntime> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _disposing = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private bool _shuttingDown;

    public int Count => _sessions.Count;

    public bool IsShuttingDown
    {
        get
        {
            lock (_gate)
            {
                return _shuttingDown;
            }
        }
    }

    public enum BeginTurnStatus
    {
        Ok,
        NotFound,
        ShuttingDown,
        Busy,
    }

    public bool TryGet(string sessionId, out SessionRuntime runtime) =>
        _sessions.TryGetValue(sessionId, out runtime!);

    /// <summary>
    /// Atomically looks up the session and begins a turn under the registry lock so idle reaping,
    /// closing, or shutdown cannot race between lookup and <see cref="SessionRuntime.TryBeginTurn"/>.
    /// </summary>
    public BeginTurnStatus TryBeginTurn(
        string sessionId,
        CancellationToken ct,
        out SessionRuntime? runtime,
        out CancellationTokenSource? turnCts)
    {
        lock (_gate)
        {
            if (_shuttingDown)
            {
                runtime = null;
                turnCts = null;
                return BeginTurnStatus.ShuttingDown;
            }

            if (!_sessions.TryGetValue(sessionId, out var found))
            {
                runtime = null;
                turnCts = null;
                return BeginTurnStatus.NotFound;
            }

            if (!found.TryBeginTurn(ct, out var cts))
            {
                runtime = found;
                turnCts = null;
                return BeginTurnStatus.Busy;
            }

            runtime = found;
            turnCts = cts;
            return BeginTurnStatus.Ok;
        }
    }

    public SessionRuntime[] SnapshotSessions() => _sessions.Values.ToArray();

    /// <summary>
    /// Registers a freshly opened runtime unless shutdown is already in progress (in which case
    /// the runtime is disposed immediately and <paramref name="createShuttingDownException"/> is thrown).
    /// Disposes any previously registered runtime with the same id.
    /// </summary>
    public async Task RegisterAsync(
        SessionRuntime runtime,
        string displacedReason,
        string displacedKind,
        Func<Exception> createShuttingDownException)
    {
        SessionRuntime? displaced = null;
        var shuttingDown = false;
        lock (_gate)
        {
            if (_shuttingDown)
            {
                shuttingDown = true;
            }
            else
            {
                if (_sessions.TryGetValue(runtime.SessionId, out var existing) &&
                    !ReferenceEquals(existing, runtime))
                {
                    displaced = existing;
                }

                _sessions[runtime.SessionId] = runtime;
            }
        }

        if (shuttingDown)
        {
            await DisposeSafeAsync(runtime, "shutdown", "normal").ConfigureAwait(false);
            throw createShuttingDownException();
        }

        if (displaced is not null)
        {
            await DisposeSafeAsync(displaced, displacedReason, displacedKind).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Atomically removes a live session (if present) and registers its disposal task in
    /// <c>_disposing</c>, or returns the existing in-flight disposal task so concurrent close/delete
    /// callers wait for the same cleanup rather than racing on <see cref="SessionLock"/>.
    /// </summary>
    public (bool RemovedLive, SessionRuntime? RemovedRuntime, Task DisposeTask) StartDisposing(
        string sessionId,
        string reason,
        string kind,
        SessionRuntime? expectedRuntime = null,
        Action<SessionRuntime>? beforeDispose = null)
    {
        lock (_gate)
        {
            var removed = expectedRuntime is not null
                ? _sessions.TryRemove(new KeyValuePair<string, SessionRuntime>(sessionId, expectedRuntime))
                    ? expectedRuntime
                    : null
                : _sessions.TryRemove(sessionId, out var found)
                    ? found
                    : null;

            if (removed is not null)
            {
                beforeDispose?.Invoke(removed);
                var task = TrackDisposalLocked(sessionId, removed, reason, kind);
                return (true, removed, task);
            }

            return (false, null, _disposing.TryGetValue(sessionId, out var pending) ? pending : Task.CompletedTask);
        }
    }

    /// <summary>
    /// Atomically checks idle eligibility and starts disposal under the registry lock so the idle
    /// reaper cannot tear down a session that just began a turn or raced with shutdown.
    /// </summary>
    public (bool Reaped, Task DisposeTask) TryStartReapingIdle(
        string sessionId,
        DateTimeOffset now,
        TimeSpan idleTimeout,
        Action<SessionRuntime>? beforeDispose = null)
    {
        lock (_gate)
        {
            if (_shuttingDown || !_sessions.TryGetValue(sessionId, out var runtime))
            {
                return (false, Task.CompletedTask);
            }

            if (runtime.IsTurnActive || now - runtime.LastActivityAt < idleTimeout)
            {
                return (false, Task.CompletedTask);
            }

            if (!_sessions.TryRemove(new KeyValuePair<string, SessionRuntime>(sessionId, runtime)))
            {
                return (false, Task.CompletedTask);
            }

            beforeDispose?.Invoke(runtime);
            var task = TrackDisposalLocked(sessionId, runtime, "idle_timeout", "close");
            return (true, task);
        }
    }

    /// <summary>
    /// Transitions to shutting-down state and atomically captures all live runtimes plus all
    /// already in-flight disposal tasks so shutdown awaits every seal/lock release.
    /// </summary>
    public bool BeginShutdown(out SessionRuntime[] liveRuntimes, out Task[] pendingDisposals)
    {
        lock (_gate)
        {
            if (_shuttingDown)
            {
                liveRuntimes = [];
                pendingDisposals = [];
                return false;
            }

            _shuttingDown = true;
            liveRuntimes = _sessions.Values.ToArray();
            _sessions.Clear();
            pendingDisposals = _disposing.Values.ToArray();
            return true;
        }
    }

    public Task DisposeSafeAsync(SessionRuntime runtime, string reason, string kind) =>
        DisposeCoreAsync(runtime, reason, kind);

    private Task TrackDisposalLocked(string sessionId, SessionRuntime runtime, string reason, string kind)
    {
        var task = DisposeCoreAsync(runtime, reason, kind);
        _disposing[sessionId] = task;
        _ = task.ContinueWith(
            static (_, state) =>
            {
                var (map, id, expected) = ((ConcurrentDictionary<string, Task>, string, Task))state!;
                map.TryRemove(new KeyValuePair<string, Task>(id, expected));
            },
            (_disposing, sessionId, task),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private async Task DisposeCoreAsync(SessionRuntime runtime, string reason, string kind)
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
}
