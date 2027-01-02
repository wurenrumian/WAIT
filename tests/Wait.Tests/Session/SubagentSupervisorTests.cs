using System.Collections.Concurrent;
using Wait.Cli.Config;
using Wait.Cli.Session;
using Wait.Tests.Providers;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SubagentSupervisorTests
{
    private static SubagentsConfig Limits(int maxConcurrent = 2, int maxRuns = 4, int timeoutMs = 60_000) => new()
    {
        Enabled = true,
        MaxConcurrent = maxConcurrent,
        MaxRunsPerTurn = maxRuns,
        MaxStepsPerRun = 12,
        TimeoutMs = timeoutMs,
    };

    [Fact]
    public async Task Scheduler_GrantsGlobalAndSessionCapsTogether_AndCancelsQueuedWaiters()
    {
        var scheduler = new SubagentScheduler(globalLimit: 2);
        var a1 = await scheduler.AcquireAsync("a", 1, CancellationToken.None);
        var a2Task = scheduler.AcquireAsync("a", 1, CancellationToken.None).AsTask();
        Assert.False(a2Task.IsCompleted);

        var b1 = await scheduler.AcquireAsync("b", 1, CancellationToken.None);
        Assert.Equal(2, scheduler.ActiveCount);

        var b2Task = scheduler.AcquireAsync("b", 1, CancellationToken.None).AsTask();
        Assert.False(b2Task.IsCompleted);
        Assert.False(a2Task.IsCompleted);

        await a1.DisposeAsync();
        var a2 = await a2Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, scheduler.ActiveCount);
        Assert.False(b2Task.IsCompleted);

        using var queuedCts = new CancellationTokenSource();
        var cancelledTask = scheduler.AcquireAsync("b", 1, queuedCts.Token).AsTask();
        Assert.False(cancelledTask.IsCompleted);
        await queuedCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, scheduler.ActiveCount);

        await a2.DisposeAsync();
        await b1.DisposeAsync();
        var b2 = await b2Task.WaitAsync(TimeSpan.FromSeconds(2));
        await b2.DisposeAsync();
        Assert.Equal(0, scheduler.ActiveCount);
    }

    [Fact]
    public async Task Supervisor_RunsParallelUpToLimit_AndReturnsResultsInInputOrder()
    {
        var gates = new Dictionary<string, TaskCompletionSource>(StringComparer.Ordinal)
        {
            ["a"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ["b"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ["c"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var startSignals = new Dictionary<string, TaskCompletionSource>(StringComparer.Ordinal)
        {
            ["a"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ["b"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ["c"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var startedNames = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var twoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new object();
        var active = 0;
        var maxActive = 0;

        var supervisor = new RunSupervisor(
            "session-1",
            async (ctx, _) =>
            {
                startedNames[ctx.Name] = 0;
                lock (gate)
                {
                    active++;
                    maxActive = Math.Max(maxActive, active);
                    if (startedNames.Count == 2)
                    {
                        twoStarted.TrySetResult();
                    }
                }

                startSignals[ctx.Name].TrySetResult();
                await gates[ctx.Name].Task;
                lock (gate)
                {
                    active--;
                }

                return new SubagentOutcome(true, Summary: "result-" + ctx.Name, InputTokens: 1, OutputTokens: 2);
            },
            Limits(maxConcurrent: 2),
            new SubagentScheduler(4),
            cancelGraceMs: 500);
        supervisor.BeginTurn(CancellationToken.None);

        var receipt = supervisor.StartBatch(
        [
            new RunRequest("a", "scout", "pa"),
            new RunRequest("b", "scout", "pb"),
            new RunRequest("c", "scout", "pc"),
        ]);
        await twoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var firstTwo = startedNames.Keys.OrderBy(static n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(2, firstTwo.Length);
        var pendingName = new[] { "a", "b", "c" }.Single(n => !startedNames.ContainsKey(n));
        Assert.False(startSignals[pendingName].Task.IsCompleted);
        Assert.Equal(2, maxActive);

        gates[firstTwo[0]].TrySetResult();
        await startSignals[pendingName].Task.WaitAsync(TimeSpan.FromSeconds(5));
        gates[firstTwo[1]].TrySetResult();
        gates[pendingName].TrySetResult();

        var results = await supervisor.WaitAsync(receipt.RunIds, waitAny: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["a", "b", "c"], results.Select(static r => r.Name));
        Assert.All(results, static r => Assert.Equal(RunState.Completed, r.State));
        Assert.All(results, static r => Assert.Equal(1, r.InputTokens));
        Assert.All(results, static r => Assert.Equal(2, r.OutputTokens));
        Assert.Equal(2, maxActive);
        await supervisor.EndTurnAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Supervisor_BudgetCountsQueuedCancelledRuns_AndRejectsWholeBatch()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executed = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var supervisor = new RunSupervisor(
            "session-1",
            async (ctx, _) =>
            {
                executed[ctx.Name] = 0;
                started.TrySetResult();
                await gate.Task;
                return new SubagentOutcome(true, Summary: ctx.Name + " done");
            },
            Limits(maxConcurrent: 1, maxRuns: 2),
            new SubagentScheduler(4),
            cancelGraceMs: 500);
        supervisor.BeginTurn(CancellationToken.None);

        var receipt = supervisor.StartBatch(
        [
            new RunRequest("first", "scout", "p1"),
            new RunRequest("second", "scout", "p2"),
        ]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // With maxConcurrent=1 exactly one run holds the slot; the other is still queued.
        var snapshots = receipt.RunIds.Select(id => supervisor.GetSnapshot(id)!).ToArray();
        var running = snapshots.Single(static s => s.State == RunState.Running);
        var queued = snapshots.Single(static s => s.State == RunState.Queued);

        var cancelled = supervisor.CancelRun(queued.RunId, "manual");
        Assert.NotNull(cancelled);
        Assert.True(cancelled!.State is RunState.Cancelling or RunState.Cancelled, $"state={cancelled.State}");
        var settled = await supervisor.WaitAsync([queued.RunId], waitAny: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunState.Cancelled, settled[0].State);
        Assert.Equal("manual", settled[0].Reason);
        Assert.False(executed.ContainsKey(queued.Name));
        Assert.True(executed.ContainsKey(running.Name));

        var error = Assert.Throws<RunLimitException>(() => supervisor.StartBatch([new RunRequest("third", "scout", "p")]));
        Assert.Contains("budget", error.Message, StringComparison.OrdinalIgnoreCase);

        gate.TrySetResult();
        var finished = await supervisor.WaitAsync([running.RunId], waitAny: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunState.Completed, finished[0].State);
        await supervisor.EndTurnAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Supervisor_FirstTerminalWins_LateSuccessCannotOverrideCancel()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = new RunSupervisor(
            "session-1",
            async (ctx, ct) =>
            {
                if (ctx.Name == "slow")
                {
                    slowStarted.TrySetResult();
                    await slowGate.Task; // deliberately ignores cancellation to return a late success
                    return new SubagentOutcome(true, Summary: "late success");
                }

                await Task.Yield();
                return new SubagentOutcome(true, Summary: "fast success");
            },
            Limits(),
            new SubagentScheduler(4),
            cancelGraceMs: 5000);
        supervisor.BeginTurn(CancellationToken.None);

        var receipt = supervisor.StartBatch(
        [
            new RunRequest("slow", "scout", "p"),
            new RunRequest("fast", "scout", "p"),
        ]);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var fast = await supervisor.WaitAsync([receipt.RunIds[1]], waitAny: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunState.Completed, fast[0].State);
        var cancelCompleted = supervisor.CancelRun(receipt.RunIds[1], "manual");
        Assert.Equal(RunState.Completed, cancelCompleted!.State);

        var slowCancelling = supervisor.CancelRun(receipt.RunIds[0], "manual");
        Assert.Equal(RunState.Cancelling, slowCancelling!.State);

        slowGate.TrySetResult();
        var slow = await supervisor.WaitAsync([receipt.RunIds[0]], waitAny: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunState.Cancelled, slow[0].State);
        Assert.Equal("manual", slow[0].Reason);
        Assert.Null(slow[0].Summary);
        await supervisor.EndTurnAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Supervisor_Timeout_CooperativeRunIsCancelled_UncooperativeIsInterruptedAndHoldsSlot()
    {
        var clock = new FiringTimeProvider(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var coopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cooperative = new RunSupervisor(
            "session-1",
            async (_, ct) =>
            {
                coopStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new SubagentOutcome(true, Summary: "never");
            },
            Limits(maxConcurrent: 1, timeoutMs: 60_000),
            new SubagentScheduler(4),
            timeProvider: clock,
            cancelGraceMs: 5_000);
        cooperative.BeginTurn(CancellationToken.None);
        var receipt = cooperative.StartBatch([new RunRequest("coop", "scout", "p")]);
        await coopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMilliseconds(60_000));
        var done = await cooperative.WaitAsync(receipt.RunIds, waitAny: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunState.Cancelled, done[0].State);
        Assert.Equal("timeout", done[0].Reason);
        await cooperative.EndTurnAsync(TimeSpan.FromSeconds(1));

        var uncooperativeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new SubagentScheduler(4);
        var uncooperative = new RunSupervisor(
            "session-2",
            async (_, _) =>
            {
                stuckStarted.TrySetResult();
                await uncooperativeGate.Task;
                return new SubagentOutcome(true, Summary: "late");
            },
            Limits(maxConcurrent: 1, timeoutMs: 60_000),
            scheduler,
            timeProvider: clock,
            cancelGraceMs: 5_000);
        uncooperative.BeginTurn(CancellationToken.None);
        var receipt2 = uncooperative.StartBatch([new RunRequest("stuck", "scout", "p")]);
        await stuckStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMilliseconds(60_000));
        clock.Advance(TimeSpan.FromMilliseconds(5_000));
        var interrupted = await uncooperative.WaitAsync(receipt2.RunIds, waitAny: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunState.Interrupted, interrupted[0].State);
        Assert.Equal("timeout", interrupted[0].Reason);
        Assert.Equal(1, scheduler.ActiveCount);

        uncooperativeGate.TrySetResult();
        var execution = uncooperative.GetExecutionTask(receipt2.RunIds[0]);
        Assert.NotNull(execution);
        await execution!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, scheduler.ActiveCount);
        Assert.Equal(RunState.Interrupted, uncooperative.GetSnapshot(receipt2.RunIds[0])!.State);
        await uncooperative.EndTurnAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Supervisor_WaiterCancellation_DoesNotCancelRuns()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = new RunSupervisor(
            "session-1",
            async (_, _) =>
            {
                started.TrySetResult();
                await gate.Task;
                return new SubagentOutcome(true, Summary: "ok");
            },
            Limits(),
            new SubagentScheduler(4),
            cancelGraceMs: 500);
        supervisor.BeginTurn(CancellationToken.None);
        var receipt = supervisor.StartBatch([new RunRequest("slow", "scout", "p")]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var waitCts = new CancellationTokenSource();
        var waitTask = supervisor.WaitAsync(receipt.RunIds, waitAny: false, waitCts.Token);
        await waitCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(RunState.Running, supervisor.GetSnapshot(receipt.RunIds[0])!.State);

        gate.TrySetResult();
        var final = await supervisor.WaitAsync(receipt.RunIds, waitAny: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunState.Completed, final[0].State);
        await supervisor.EndTurnAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Supervisor_LogsAcceptanceBeforeStart_EmitsEvents_AndRollsBackOnLogFailure()
    {
        var events = new RecordingEventSink();
        var accepted = new List<RunAcceptedRecord>();
        var terminals = new ConcurrentBag<RunSnapshot>();
        var startedFlag = 0;
        var supervisor = new RunSupervisor(
            "session-1",
            async (ctx, _) =>
            {
                Interlocked.Exchange(ref startedFlag, 1);
                ctx.ReportProgress("step 1");
                await Task.Yield();
                return new SubagentOutcome(true, Summary: "ok", Error: null);
            },
            Limits(),
            new SubagentScheduler(4),
            events: events,
            onBatchAccepted: record =>
            {
                Assert.Equal(0, Volatile.Read(ref startedFlag));
                accepted.Add(record);
            },
            onRunTerminal: snapshot => terminals.Add(snapshot),
            cancelGraceMs: 500);
        supervisor.BeginTurn(CancellationToken.None);
        var receipt = supervisor.StartBatch(
        [
            new RunRequest("a", "scout", "p"),
            new RunRequest("b", "scout", "p"),
        ],
        onUpdate: _ => { });
        var results = await supervisor.WaitAsync(receipt.RunIds, waitAny: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, static r => Assert.Equal(RunState.Completed, r.State));
        Assert.Single(accepted);
        Assert.Equal(receipt.BatchId, accepted[0].BatchId);
        Assert.Equal(2, accepted[0].Runs.Count);
        Assert.Equal(2, terminals.Count);
        Assert.Contains(events.Events, static e => e.EventType == "run_started");
        Assert.Contains(events.Events, static e => e.EventType == "run_progress" && e.Snapshot.Progress == "step 1");
        Assert.Equal(2, events.Events.Count(static e => e.EventType == "run_finished"));
        await supervisor.EndTurnAsync(TimeSpan.FromSeconds(1));

        // Acceptance log failure: batch rejected and nothing starts, budget restored.
        var neverStarted = false;
        var failing = new RunSupervisor(
            "session-2",
            (_, _) =>
            {
                neverStarted = true;
                return Task.FromResult(new SubagentOutcome(true, Summary: "ok"));
            },
            Limits(maxRuns: 2),
            new SubagentScheduler(4),
            onBatchAccepted: _ => throw new IOException("disk full"),
            cancelGraceMs: 500);
        failing.BeginTurn(CancellationToken.None);
        var error = Assert.Throws<RunLimitException>(() => failing.StartBatch([new RunRequest("x", "scout", "p")]));
        Assert.Contains("persist", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(neverStarted);
        Assert.Equal(2, failing.RemainingBudget);
        await failing.EndTurnAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Supervisor_TurnCancellation_CancelsDescendants_RunCancelIsScoped()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = new RunSupervisor(
            "session-1",
            async (_, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new SubagentOutcome(true, Summary: "never");
            },
            Limits(),
            new SubagentScheduler(4),
            cancelGraceMs: 1000);
        using var turnCts = new CancellationTokenSource();
        supervisor.BeginTurn(turnCts.Token);
        var receipt = supervisor.StartBatch([new RunRequest("long", "scout", "p")]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await turnCts.CancelAsync();
        var results = await supervisor.WaitAsync(receipt.RunIds, waitAny: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunState.Cancelled, results[0].State);
        Assert.Equal("cancelled", results[0].Reason);
        await supervisor.EndTurnAsync(TimeSpan.FromSeconds(1));
        Assert.Null(supervisor.GetSnapshot(receipt.RunIds[0]));
    }

    private sealed class RecordingEventSink : ISessionRunEventSink
    {
        private readonly Lock _gate = new();
        private readonly List<(string SessionId, string EventType, RunSnapshot Snapshot)> _events = [];

        public IReadOnlyList<(string SessionId, string EventType, RunSnapshot Snapshot)> Events
        {
            get
            {
                lock (_gate)
                {
                    return [.. _events];
                }
            }
        }

        public void PublishRunEvent(string sessionId, string eventType, RunSnapshot snapshot)
        {
            lock (_gate)
            {
                _events.Add((sessionId, eventType, snapshot));
            }
        }
    }
}
