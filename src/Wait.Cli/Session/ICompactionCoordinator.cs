using Wait.Cli.Config;
using Wait.Cli.Context;

namespace Wait.Cli.Session;

/// <summary>Reason a compaction run was requested.</summary>
public enum CompactionTrigger
{
    Auto,
    Idle,
    Manual,
    Overflow,
    Incomplete,
    Agent,
}

/// <summary>Optional guidance supplied by an agent-initiated <c>compact</c> tool call.</summary>
public sealed record CompactionOptions(
    string? Focus = null,
    IReadOnlyList<string>? Keep = null,
    string? ForNext = null,
    string? Notes = null);

public sealed record CompactionOutcome(bool Applied, string? Reply, string? Error);

/// <summary>
/// Coordinates automatic context reduction, auto/idle/manual/manual compaction and background
/// pre-summary. Extracted from <see cref="SessionRuntime"/>; holds only configuration, store,
/// host sink and <see cref="SessionContextState"/>.
/// </summary>
public interface ICompactionCoordinator : IAsyncDisposable
{
    Task<List<MessageFingerprint>?> MaybeAutoReduceAsync(SessionContextState state, CancellationToken ct);

    Task<CompactionOutcome> CompactAsync(CompactionTrigger trigger, CancellationToken ct);

    Task<CompactionOutcome> CompactAsync(CompactionTrigger trigger, string? focus, CancellationToken ct);

    Task<CompactionOutcome> CompactAsync(CompactionTrigger trigger, CompactionOptions options, CancellationToken ct);

    void SchedulePreSummaryIfEligible(SessionContextState state);

    Task<bool> TryAutoCompactAsync(ResolvedModel model, CancellationToken ct);

    Task<bool> MaybeRunIdleCompactionAsync(bool ignoreActiveTurn, CancellationToken ct);

    void CancelPreSummary(bool clearCache);
}
