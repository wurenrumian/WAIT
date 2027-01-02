namespace Wait.Cli.Session;

/// <summary>
/// Grants subagent execution slots from two caps at once: a process-wide limit and a per-root-session
/// limit. Waiting requests hold no slot; grants rotate round-robin across waiting sessions so one
/// session with a deep queue cannot starve another session.
/// </summary>
internal sealed class SubagentScheduler
{
    public const int DefaultGlobalLimit = 4;

    private readonly Lock _gate = new();
    private readonly int _globalLimit;
    private readonly Dictionary<string, int> _activeBySession = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<Waiter>> _waitersBySession = new(StringComparer.Ordinal);
    private readonly Queue<string> _sessionOrder = new();
    private int _active;

    public SubagentScheduler(int globalLimit = DefaultGlobalLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(globalLimit, 1);

        _globalLimit = globalLimit;
    }

    public static SubagentScheduler Shared { get; } = new();

    internal int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _active;
            }
        }
    }

    public ValueTask<IAsyncDisposable> AcquireAsync(string sessionId, int sessionLimit, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        if (sessionLimit < 1)
        {
            sessionLimit = 1;
        }

        ct.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (_gate)
        {
            waiter = new Waiter(this, sessionId, sessionLimit);
            if (!_waitersBySession.TryGetValue(sessionId, out var queue))
            {
                queue = new Queue<Waiter>();
                _waitersBySession[sessionId] = queue;
                _sessionOrder.Enqueue(sessionId);
            }

            queue.Enqueue(waiter);
            GrantLocked();
        }

        if (ct.CanBeCanceled && !waiter.Completion.Task.IsCompleted)
        {
            waiter.Registration = ct.Register(static state => ((Waiter)state!).Cancel(), waiter);
        }

        return AwaitWaiterAsync(waiter);
    }

    private static async ValueTask<IAsyncDisposable> AwaitWaiterAsync(Waiter waiter)
    {
        try
        {
            return await waiter.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            waiter.Registration.Dispose();
        }
    }

    private void Release(string sessionId)
    {
        lock (_gate)
        {
            if (_active > 0)
            {
                _active--;
            }

            if (_activeBySession.TryGetValue(sessionId, out var active))
            {
                if (active <= 1)
                {
                    _activeBySession.Remove(sessionId);
                }
                else
                {
                    _activeBySession[sessionId] = active - 1;
                }
            }

            GrantLocked();
        }
    }

    internal void CancelWaiter(Waiter waiter)
    {
        lock (_gate)
        {
            if (waiter.Done)
            {
                return;
            }

            waiter.Done = true;
        }

        waiter.Completion.TrySetCanceled();
    }

    private void GrantLocked()
    {
        // Rotate by session (not by individual waiter node): each eligible session gets one grant
        // per turn around the ring before moving to the tail, preventing a session with many queued
        // waiters from monopolizing global slots ahead of other sessions.
        var scanned = 0;
        var sessionCount = _sessionOrder.Count;
        while (_active < _globalLimit && sessionCount > 0 && scanned < sessionCount)
        {
            var sessionId = _sessionOrder.Dequeue();
            if (!_waitersBySession.TryGetValue(sessionId, out var queue))
            {
                sessionCount--;
                continue;
            }

            while (queue.Count > 0 && queue.Peek().Done)
            {
                queue.Dequeue();
            }

            if (queue.Count == 0)
            {
                _waitersBySession.Remove(sessionId);
                sessionCount--;
                continue;
            }

            var waiter = queue.Peek();
            _activeBySession.TryGetValue(sessionId, out var sessionActive);
            if (sessionActive >= waiter.SessionLimit)
            {
                _sessionOrder.Enqueue(sessionId);
                scanned++;
                continue;
            }

            queue.Dequeue();
            waiter.Done = true;
            _active++;
            _activeBySession[sessionId] = sessionActive + 1;
            waiter.Completion.TrySetResult(new Lease(this, sessionId));

            while (queue.Count > 0 && queue.Peek().Done)
            {
                queue.Dequeue();
            }

            if (queue.Count > 0)
            {
                _sessionOrder.Enqueue(sessionId);
            }
            else
            {
                _waitersBySession.Remove(sessionId);
                sessionCount--;
            }

            scanned = 0;
        }
    }

    internal sealed class Waiter(SubagentScheduler owner, string sessionId, int sessionLimit)
    {
        public string SessionId { get; } = sessionId;
        public int SessionLimit { get; } = sessionLimit;
        public TaskCompletionSource<IAsyncDisposable> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Registration { get; set; }
        public bool Done { get; set; }

        public void Cancel() => owner.CancelWaiter(this);
    }

    private sealed class Lease(SubagentScheduler owner, string sessionId) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(sessionId);
            }

            return ValueTask.CompletedTask;
        }
    }
}
