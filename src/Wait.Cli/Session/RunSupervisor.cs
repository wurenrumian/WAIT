using System.Collections.Concurrent;
using Wait.Cli.Config;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>Batch receipt returned once a batch is registered and accepted (runs not necessarily started).</summary>
internal sealed record RunBatchReceipt(string BatchId, string TurnId, IReadOnlyList<string> RunIds);

/// <summary>
/// Turn-scoped lifecycle manager for subagent runs. Each accepted turn has a fresh scope; runs are
/// registered before any work starts, bounded by per-session/global slots and per-turn budget, and
/// terminal state is decided exactly once (a late success can never override a cancel that won).
/// Execution semantics stay in the injected executor; snapshots are the only state exposed.
/// </summary>
internal sealed class RunSupervisor
{
    private const string BatchPrefix = "b";
    private const string RunPrefix = "r";
    private const string TurnPrefix = "t";

    private readonly string _sessionId;
    private readonly Func<RunExecutionContext, CancellationToken, Task<SubagentOutcome>> _executor;
    private readonly SubagentsConfig _config;
    private readonly SubagentScheduler _scheduler;
    private readonly TimeProvider _time;
    private readonly TraceLogger? _trace;
    private readonly ISessionRunEventSink? _events;
    private readonly Action<RunAcceptedRecord>? _onBatchAccepted;
    private readonly Action<RunSnapshot>? _onRunTerminal;
    private readonly TimeSpan _cancelGrace;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, RunEntry> _runs = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<RunSnapshot> _completedInbox = new();
    private TurnScope? _scope;
    private long _sequence;

    public RunSupervisor(
        string sessionId,
        Func<RunExecutionContext, CancellationToken, Task<SubagentOutcome>> executor,
        SubagentsConfig config,
        SubagentScheduler? scheduler = null,
        TimeProvider? timeProvider = null,
        TraceLogger? trace = null,
        ISessionRunEventSink? events = null,
        Action<RunAcceptedRecord>? onBatchAccepted = null,
        Action<RunSnapshot>? onRunTerminal = null,
        int cancelGraceMs = 2000)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(config);
        _sessionId = sessionId;
        _executor = executor;
        _config = config;
        _scheduler = scheduler ?? SubagentScheduler.Shared;
        _time = timeProvider ?? TimeProvider.System;
        _trace = trace;
        _events = events;
        _onBatchAccepted = onBatchAccepted;
        _onRunTerminal = onRunTerminal;
        _cancelGrace = TimeSpan.FromMilliseconds(Math.Max(1, cancelGraceMs));
    }

    public string SessionId => _sessionId;

    public SubagentsConfig Config => _config;

    public int RemainingBudget
    {
        get
        {
            lock (_gate)
            {
                if (_scope is null || _scope.Closed)
                {
                    return 0;
                }

                return Math.Max(0, _config.MaxRunsPerTurn - _scope.Accepted);
            }
        }
    }

    public bool HasActiveTurn
    {
        get
        {
            lock (_gate)
            {
                return _scope is { Closed: false };
            }
        }
    }

    public void BeginTurn(CancellationToken turnCt)
    {
        TurnScope scope;
        TurnScope? previous;
        lock (_gate)
        {
            previous = _scope;
            if (previous is not null)
            {
                previous.Closed = true;
            }

            scope = new TurnScope(NextId(TurnPrefix), turnCt);
            _scope = scope;
        }

        if (previous is not null)
        {
            previous.Registration.Dispose();
            CancelTurnScopedRunsOfScope(previous, "cancelled");
        }

        if (turnCt.CanBeCanceled)
        {
            scope.Registration = turnCt.Register(
                static state =>
                {
                    var (supervisor, capturedScope) = ((RunSupervisor, TurnScope))state!;
                    supervisor.CancelTurnScopedRunsOfScope(capturedScope, "cancelled");
                },
                (this, scope));
        }
    }

    /// <summary>Reject a batch before any permission prompt or side effect when the turn budget is short.</summary>
    public void EnsureCanStart(int count)
    {
        if (count <= 0)
        {
            throw new RunLimitException("Empty task batch.");
        }

        lock (_gate)
        {
            var scope = _scope;
            if (scope is null || scope.Closed)
            {
                throw new RunLimitException("No active turn for subagent dispatch.");
            }

            var remaining = _config.MaxRunsPerTurn - scope.Accepted;
            if (count > remaining)
            {
                throw new RunLimitException(
                    $"Subagent run budget exceeded for this turn (max {_config.MaxRunsPerTurn}, remaining {Math.Max(0, remaining)}).");
            }
        }
    }

    /// <summary>
    /// Registers every run of a batch before starting any execution. The acceptance log callback
    /// runs before execution begins; if it fails, no run starts and the budget is restored.
    /// </summary>
    public RunBatchReceipt StartBatch(IReadOnlyList<RunRequest> requests, Action<RunSnapshot>? onUpdate = null)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            throw new RunLimitException("Empty task batch.");
        }

        var entries = new List<RunEntry>(requests.Count);
        TurnScope scope;
        RunAcceptedRecord record;
        lock (_gate)
        {
            scope = _scope ?? throw new RunLimitException("No active turn for subagent dispatch.");
            if (scope.Closed)
            {
                throw new RunLimitException("No active turn for subagent dispatch.");
            }

            if (scope.Accepted + requests.Count > _config.MaxRunsPerTurn)
            {
                throw new RunLimitException(
                    $"Subagent run budget exceeded for this turn (max {_config.MaxRunsPerTurn}, remaining {Math.Max(0, _config.MaxRunsPerTurn - scope.Accepted)}).");
            }

            var batchId = NextId(BatchPrefix);
            var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            foreach (var request in requests)
            {
                var run = new RunEntry
                {
                    Supervisor = this,
                    RunId = NextId(RunPrefix),
                    BatchId = batchId,
                    TurnId = scope.TurnId,
                    Name = request.Name,
                    Agent = request.Agent,
                    Kind = string.IsNullOrWhiteSpace(request.Kind) ? "subagent" : request.Kind,
                    Lifetime = request.Lifetime,
                    Payload = request.Payload,
                    CreatedAtMs = nowMs,
                    OnUpdate = onUpdate,
                };
                run.Cts = request.Lifetime == RunLifetime.TurnScoped
                    ? CancellationTokenSource.CreateLinkedTokenSource(scope.TurnCt)
                    : new CancellationTokenSource();
                entries.Add(run);
            }

            record = new RunAcceptedRecord(
                batchId,
                scope.TurnId,
                entries
                    .Select(static run => new RunAcceptedItem(run.RunId, run.Name, run.Agent, run.Kind))
                    .ToArray());
            scope.Accepted += entries.Count;
            foreach (var run in entries)
            {
                scope.Runs.Add(run);
                _runs[run.RunId] = run;
            }
        }

        try
        {
            _onBatchAccepted?.Invoke(record);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                scope.Accepted -= entries.Count;
                foreach (var run in entries)
                {
                    scope.Runs.Remove(run);
                    _runs.Remove(run.RunId);
                    run.Cts.Dispose();
                }
            }

            throw new RunLimitException($"Failed to persist run acceptance: {ex.Message}");
        }

        var timeout = TimeSpan.FromMilliseconds(_config.TimeoutMs);
        foreach (var run in entries)
        {
            run.TimeoutTimer = _time.CreateTimer(
                static state =>
                {
                    var runEntry = (RunEntry)state!;
                    runEntry.Supervisor.RequestCancel(runEntry, "timeout");
                },
                run,
                timeout,
                Timeout.InfiniteTimeSpan);
            var captured = run;
            run.Execution = Task.Run(() => ExecuteRunAsync(scope, captured));
        }

        return new RunBatchReceipt(record.BatchId, record.TurnId, entries.Select(static run => run.RunId).ToArray());
    }

    /// <summary>
    /// Waits for all (default) or any requested runs. Cancelling <paramref name="ct"/> releases only
    /// the wait; runs keep executing until cancelled explicitly or with the turn.
    /// </summary>
    public async Task<IReadOnlyList<RunSnapshot>> WaitAsync(
        IReadOnlyList<string> runIds,
        bool waitAny,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runIds);
        if (runIds.Count == 0)
        {
            throw new RunLimitException("No run ids to wait for.");
        }

        var entries = new List<RunEntry>(runIds.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var runId in runIds)
            {
                if (string.IsNullOrWhiteSpace(runId) || !seen.Add(runId))
                {
                    throw new RunLimitException($"Invalid or duplicate run id: {runId}");
                }

                if (!_runs.TryGetValue(runId, out var entry))
                {
                    throw new RunLimitException($"Unknown run id: {runId}");
                }

                entries.Add(entry);
            }
        }

        if (waitAny)
        {
            await Task.WhenAny(entries.Select(static entry => (Task)entry.Terminal.Task))
                .WaitAsync(ct)
                .ConfigureAwait(false);
            var settled = new List<RunSnapshot>();
            foreach (var entry in entries)
            {
                if (entry.Terminal.Task.IsCompletedSuccessfully)
                {
                    settled.Add(entry.Terminal.Task.Result);
                }
            }

            return settled;
        }

        await Task.WhenAll(entries.Select(static entry => entry.Terminal.Task))
            .WaitAsync(ct)
            .ConfigureAwait(false);
        return entries.Select(static entry => entry.Terminal.Task.Result).ToArray();
    }

    public RunSnapshot? GetSnapshot(string runId)
    {
        lock (_gate)
        {
            return _runs.TryGetValue(runId, out var entry) ? entry.Snapshot() : null;
        }
    }

    /// <summary>Execution task of a run (test hook for observing slot release after interrupt).</summary>
    internal Task? GetExecutionTask(string runId)
    {
        lock (_gate)
        {
            return _runs.TryGetValue(runId, out var entry) ? entry.Execution : null;
        }
    }

    public IReadOnlyList<RunSnapshot> ListSnapshots()
    {
        lock (_gate)
        {
            return _runs.Values.Select(static run => run.Snapshot()).ToArray();
        }
    }

    /// <summary>Drains terminal snapshots queued by detached/session-scoped runs for inbox delivery.</summary>
    public IReadOnlyList<RunSnapshot> DrainCompletedInbox()
    {
        if (_completedInbox.IsEmpty)
        {
            return [];
        }

        var items = new List<RunSnapshot>();
        while (_completedInbox.TryDequeue(out var snapshot))
        {
            items.Add(snapshot);
        }

        return items;
    }

    public RunSnapshot? CancelRun(string runId, string reason)
    {
        RunEntry? entry;
        lock (_gate)
        {
            _runs.TryGetValue(runId, out entry);
        }

        if (entry is null)
        {
            return null;
        }

        RequestCancel(entry, string.IsNullOrWhiteSpace(reason) ? "cancelled" : reason);
        return GetSnapshot(runId);
    }

    public int CancelBatch(string batchId, string reason)
    {
        var targets = new List<RunEntry>();
        lock (_gate)
        {
            foreach (var run in _runs.Values)
            {
                if (string.Equals(run.BatchId, batchId, StringComparison.Ordinal) &&
                    !run.IsTerminalLocked &&
                    run.State != RunState.Cancelling)
                {
                    targets.Add(run);
                }
            }
        }

        foreach (var run in targets)
        {
            RequestCancel(run, string.IsNullOrWhiteSpace(reason) ? "cancelled" : reason);
        }

        return targets.Count;
    }

    public int CancelAll(string reason)
    {
        var targets = new List<RunEntry>();
        lock (_gate)
        {
            foreach (var run in _runs.Values)
            {
                if (!run.IsTerminalLocked && run.State != RunState.Cancelling)
                {
                    targets.Add(run);
                }
            }
        }

        foreach (var run in targets)
        {
            RequestCancel(run, string.IsNullOrWhiteSpace(reason) ? "cancelled" : reason);
        }

        return targets.Count;
    }

    /// <summary>Wait for every tracked run to reach a terminal state, bounded by timeout.</summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        Task[] waits;
        lock (_gate)
        {
            waits = _runs.Values.Select(static run => (Task)run.Terminal.Task).ToArray();
        }

        if (waits.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(waits).WaitAsync(timeout <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : timeout)
                .ConfigureAwait(false);
        }
        catch
        {
            // Bounded cleanup; non-cooperative runs stay counted in resource limits.
        }
    }

    public async Task EndTurnAsync(TimeSpan waitLimit)
    {
        TurnScope? scope;
        Task[] waits;
        lock (_gate)
        {
            scope = _scope;
            if (scope is null)
            {
                return;
            }

            scope.Closed = true;
            waits = scope.Runs
                .Where(static run => run.Lifetime == RunLifetime.TurnScoped && run.Execution is not null)
                .Select(static run => (Task)run.Terminal.Task)
                .ToArray();
        }

        CancelTurnScopedRunsOfScope(scope, "cancelled");
        if (waits.Length > 0)
        {
            try
            {
                await Task.WhenAll(waits)
                    .WaitAsync(waitLimit <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : waitLimit)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Bounded; remaining runs are isolated and counted until they exit.
            }
        }

        lock (_gate)
        {
            if (ReferenceEquals(_scope, scope))
            {
                _scope = null;
            }

            foreach (var run in scope.Runs)
            {
                if (run.Lifetime == RunLifetime.TurnScoped)
                {
                    if (run.IsTerminalLocked)
                    {
                        _runs.Remove(run.RunId);
                        run.DisposeTimers();
                    }
                    else
                    {
                        // Keep non-terminal runs tracked with their grace timer intact so they
                        // still transition to interrupted/terminal, remain visible to DrainAsync,
                        // and clean themselves up upon reaching a terminal state.
                        run.RemoveOnTerminal = true;
                    }
                }
            }
        }

        scope.Registration.Dispose();
    }

    private async Task ExecuteRunAsync(TurnScope scope, RunEntry run)
    {
        IAsyncDisposable? lease = null;
        try
        {
            try
            {
                lease = await _scheduler.AcquireAsync(_sessionId, _config.MaxConcurrent, run.Cts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                FinishCancelled(run, "cancelled");
                return;
            }

            if (!TryStartRunning(run))
            {
                FinishCancelled(run, "cancelled");
                return;
            }

            SubagentOutcome? outcome = null;
            try
            {
                var context = new RunExecutionContext(
                    run.RunId,
                    run.BatchId,
                    scope.TurnId,
                    run.Name,
                    run.Agent,
                    run.Payload,
                    stage => UpdateProgress(run, stage));
                outcome = await _executor(context, run.Cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                FinishCancelled(run, "cancelled");
                return;
            }
            catch (Exception ex)
            {
                FinishFailed(run, ex.Message);
                return;
            }

            FinishFromOutcome(run, outcome);
        }
        catch (Exception ex)
        {
            _trace?.Log("warn", $"subagent run {run.RunId} failed unexpectedly: {ex.Message}");
            FinishFailed(run, ex.Message);
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }

            // Dispose the CTS only after the executor and lease have fully unwound so an
            // uncooperative run interrupted by cancel grace never sees a disposed token source.
            run.DisposeCtsOnce();
        }
    }

    private bool TryStartRunning(RunEntry run)
    {
        RunSnapshot snapshot;
        lock (_gate)
        {
            if (run.IsTerminalLocked || run.State == RunState.Cancelling || run.State == RunState.Cancelled)
            {
                return false;
            }

            run.State = RunState.Running;
            run.StartedAtMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            run.Revision++;
            snapshot = run.Snapshot();
        }

        _events?.PublishRunEvent(_sessionId, "run_started", snapshot);
        run.OnUpdate?.Invoke(snapshot);
        return true;
    }

    private void UpdateProgress(RunEntry run, string stage)
    {
        if (string.IsNullOrWhiteSpace(stage))
        {
            return;
        }

        if (stage.Length > 240)
        {
            stage = stage[..240];
        }

        RunSnapshot snapshot;
        lock (_gate)
        {
            if (run.IsTerminalLocked || run.State != RunState.Running)
            {
                return;
            }

            if (string.Equals(run.Progress, stage, StringComparison.Ordinal))
            {
                return;
            }

            run.Progress = stage;
            run.Revision++;
            snapshot = run.Snapshot();
        }

        _events?.PublishRunEvent(_sessionId, "run_progress", snapshot);
        run.OnUpdate?.Invoke(snapshot);
    }

    private void RequestCancel(RunEntry run, string reason)
    {
        RunSnapshot? snapshot = null;
        bool firstRequest = false;
        lock (_gate)
        {
            if (run.IsTerminalLocked || run.State == RunState.Cancelling)
            {
                return;
            }

            run.State = RunState.Cancelling;
            run.Reason ??= reason;
            run.Revision++;
            snapshot = run.Snapshot();
            firstRequest = true;
        }

        if (firstRequest)
        {
            _events?.PublishRunEvent(_sessionId, "run_progress", snapshot!);
            run.OnUpdate?.Invoke(snapshot!);
            try
            {
                run.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            ScheduleGrace(run);
        }
    }

    private void CancelTurnScopedRunsOfScope(TurnScope scope, string reason)
    {
        List<RunEntry> targets = [];
        lock (_gate)
        {
            foreach (var run in scope.Runs)
            {
                if (run.Lifetime == RunLifetime.TurnScoped &&
                    !run.IsTerminalLocked &&
                    run.State != RunState.Cancelling)
                {
                    targets.Add(run);
                }
            }
        }

        foreach (var run in targets)
        {
            RequestCancel(run, reason);
        }
    }

    private void ScheduleGrace(RunEntry run)
    {
        var timer = _time.CreateTimer(
            static state =>
            {
                var runEntry = (RunEntry)state!;
                runEntry.Supervisor.FinishInterrupted(runEntry);
            },
            run,
            _cancelGrace,
            Timeout.InfiniteTimeSpan);

        var disposeImmediately = false;
        lock (_gate)
        {
            if (run.IsTerminalLocked)
            {
                disposeImmediately = true;
            }
            else
            {
                run.GraceTimer?.Dispose();
                run.GraceTimer = timer;
            }
        }

        if (disposeImmediately)
        {
            timer.Dispose();
        }
    }

    private void FinishInterrupted(RunEntry run)
    {
        bool changed = false;
        RunSnapshot? snapshot = null;
        lock (_gate)
        {
            if (run.IsTerminalLocked || run.State != RunState.Cancelling)
            {
                return;
            }

            run.State = RunState.Interrupted;
            run.Error = "cleanup timeout after cancellation";
            run.FinishedAtMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            run.Revision++;
            snapshot = run.Snapshot();
            changed = true;
        }

        if (changed)
        {
            PublishTerminal(run, snapshot!);
        }
    }

    private void FinishCancelled(RunEntry run, string defaultReason)
    {
        bool changed = false;
        RunSnapshot? snapshot = null;
        lock (_gate)
        {
            if (run.IsTerminalLocked)
            {
                return;
            }

            run.Reason ??= defaultReason;
            run.State = RunState.Cancelled;
            run.FinishedAtMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            run.Revision++;
            snapshot = run.Snapshot();
            changed = true;
        }

        if (changed)
        {
            PublishTerminal(run, snapshot!);
        }
    }

    private void FinishFailed(RunEntry run, string? error)
    {
        FinishOutcome(run, failed: true, null, error ?? "failed");
    }

    private void FinishFromOutcome(RunEntry run, SubagentOutcome? outcome)
    {
        if (outcome is null)
        {
            FinishCancelled(run, "cancelled");
            return;
        }

        FinishOutcome(run, failed: !outcome.Succeeded, outcome, outcome.Error);
    }

    private void FinishOutcome(RunEntry run, bool failed, SubagentOutcome? outcome, string? error)
    {
        bool changed = false;
        RunSnapshot? snapshot = null;
        lock (_gate)
        {
            if (run.IsTerminalLocked)
            {
                return;
            }

            if (run.State == RunState.Cancelling)
            {
                // Cancellation won the race; a late success/failure cannot rewrite the result.
                run.Reason ??= "cancelled";
                run.State = RunState.Cancelled;
            }
            else
            {
                run.State = failed ? RunState.Failed : RunState.Completed;
                run.Error = failed ? error ?? "failed" : null;
                if (outcome is not null)
                {
                    run.Summary = outcome.Summary;
                    run.InputTokens = outcome.InputTokens;
                    run.OutputTokens = outcome.OutputTokens;
                }
            }

            run.FinishedAtMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            run.Revision++;
            snapshot = run.Snapshot();
            changed = true;
        }

        if (changed)
        {
            PublishTerminal(run, snapshot!);
        }
    }

    private void PublishTerminal(RunEntry run, RunSnapshot snapshot)
    {
        lock (_gate)
        {
            run.DisposeTimers();
            if (run.RemoveOnTerminal)
            {
                _runs.Remove(run.RunId);
            }
        }

        if (run.Lifetime == RunLifetime.SessionScoped)
        {
            _completedInbox.Enqueue(snapshot);
        }

        _events?.PublishRunEvent(_sessionId, "run_finished", snapshot);
        try
        {
            _onRunTerminal?.Invoke(snapshot);
        }
        catch (Exception ex)
        {
            _trace?.Log("warn", $"run terminal log failed for {run.RunId}: {ex.Message}");
        }

        run.OnUpdate?.Invoke(snapshot);
        run.Terminal.TrySetResult(snapshot);
    }

    private string NextId(string prefix) =>
        $"{prefix}-{Interlocked.Increment(ref _sequence)}-{Guid.NewGuid().ToString("N")[..4]}";

    private sealed class TurnScope(string turnId, CancellationToken turnCt)
    {
        public string TurnId { get; } = turnId;
        public CancellationToken TurnCt { get; } = turnCt;
        public CancellationTokenRegistration Registration { get; set; }
        public int Accepted { get; set; }
        public bool Closed { get; set; }
        public List<RunEntry> Runs { get; } = [];
    }

    private sealed class RunEntry
    {
        public required RunSupervisor Supervisor { get; init; }
        public required string RunId { get; init; }
        public required string BatchId { get; init; }
        public required string TurnId { get; init; }
        public required string Name { get; init; }
        public required string Agent { get; init; }
        public required string Kind { get; init; }
        public required RunLifetime Lifetime { get; init; }
        public required object Payload { get; init; }
        public RunState State { get; set; } = RunState.Queued;
        public int Revision { get; set; }
        public string? Progress { get; set; }
        public string? Summary { get; set; }
        public string? Error { get; set; }
        public string? Reason { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CreatedAtMs { get; init; }
        public long? StartedAtMs { get; set; }
        public long? FinishedAtMs { get; set; }
        public CancellationTokenSource Cts { get; set; } = null!;
        public ITimer? TimeoutTimer { get; set; }
        public ITimer? GraceTimer { get; set; }
        public Action<RunSnapshot>? OnUpdate { get; init; }
        public Task? Execution { get; set; }
        private int _ctsDisposed;
        public bool RemoveOnTerminal { get; set; }
        public TaskCompletionSource<RunSnapshot> Terminal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsTerminalLocked => RunStates.IsTerminal(State);

        public void DisposeTimers()
        {
            TimeoutTimer?.Dispose();
            TimeoutTimer = null;
            GraceTimer?.Dispose();
            GraceTimer = null;
        }

        public void DisposeCtsOnce()
        {
            if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
            {
                Cts.Dispose();
            }
        }

        public RunSnapshot Snapshot() => new()
        {
            RunId = RunId,
            BatchId = BatchId,
            TurnId = TurnId,
            Name = Name,
            Agent = Agent,
            Kind = Kind,
            State = State,
            Revision = Revision,
            Progress = Progress,
            Summary = Summary,
            Error = Error,
            Reason = Reason,
            InputTokens = InputTokens,
            OutputTokens = OutputTokens,
            CreatedAtMs = CreatedAtMs,
            StartedAtMs = StartedAtMs,
            FinishedAtMs = FinishedAtMs,
        };
    }
}
