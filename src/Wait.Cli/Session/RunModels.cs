namespace Wait.Cli.Session;

/// <summary>Lifecycle state of one subagent run (see docs/plans/run-supervisor-and-subagents.md §6).</summary>
public enum RunState
{
    Queued,
    Running,
    Cancelling,
    Completed,
    Failed,
    Cancelled,
    Interrupted,
}

public static class RunStates
{
    public static string ToWire(RunState state) => state switch
    {
        RunState.Queued => "queued",
        RunState.Running => "running",
        RunState.Cancelling => "cancelling",
        RunState.Completed => "completed",
        RunState.Failed => "failed",
        RunState.Cancelled => "cancelled",
        RunState.Interrupted => "interrupted",
        _ => "failed",
    };

    public static bool IsTerminal(RunState state) =>
        state is RunState.Completed or RunState.Failed or RunState.Cancelled or RunState.Interrupted;
}

/// <summary>Immutable snapshot of one run; safe to hand to hosts/SSE subscribers.</summary>
public sealed record RunSnapshot
{
    public string RunId { get; init; } = string.Empty;
    public string BatchId { get; init; } = string.Empty;
    public string TurnId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Agent { get; init; } = string.Empty;
    public string Kind { get; init; } = "subagent";
    public RunState State { get; init; }
    public string Status => RunStates.ToWire(State);
    public int Revision { get; init; }
    public string? Progress { get; init; }
    public string? Summary { get; init; }
    public string? Error { get; init; }
    public string? Reason { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CreatedAtMs { get; init; }
    public long? StartedAtMs { get; init; }
    public long? FinishedAtMs { get; init; }

    public bool IsTerminal => RunStates.IsTerminal(State);
}

/// <summary>Controls whether a run is cancelled at turn end or survives until session close/explicit cancel.</summary>
public enum RunLifetime
{
    TurnScoped,
    SessionScoped,
}

/// <summary>One task item to dispatch; the payload is the caller's immutable plan.</summary>
public sealed record RunRequest(
    string Name,
    string Agent,
    object Payload,
    string Kind = "subagent",
    RunLifetime Lifetime = RunLifetime.TurnScoped);

/// <summary>Terminal outcome returned by a run executor.</summary>
public sealed record SubagentOutcome(
    bool Succeeded,
    string? Summary = null,
    string? Error = null,
    long InputTokens = 0,
    long OutputTokens = 0);

/// <summary>Context passed to a run executor. ReportProgress is non-blocking and bounded.</summary>
public sealed class RunExecutionContext(
    string runId,
    string batchId,
    string turnId,
    string name,
    string agent,
    object payload,
    Action<string> reportProgress)
{
    public string RunId { get; } = runId;
    public string BatchId { get; } = batchId;
    public string TurnId { get; } = turnId;
    public string Name { get; } = name;
    public string Agent { get; } = agent;
    public object Payload { get; } = payload;
    public void ReportProgress(string stage) => reportProgress(stage);
}

/// <summary>Batch acceptance record written to the root session log before runs start.</summary>
public sealed record RunAcceptedRecord(
    string BatchId,
    string TurnId,
    IReadOnlyList<RunAcceptedItem> Runs);

public sealed record RunAcceptedItem(string RunId, string Name, string Agent, string Kind = "subagent");

/// <summary>Thrown when a batch is rejected before any run starts (budget, empty, no turn).</summary>
public sealed class RunLimitException(string message) : Exception(message);
