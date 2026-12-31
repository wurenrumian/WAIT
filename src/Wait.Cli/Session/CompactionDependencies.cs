using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

/// <summary>Runtime-supplied ports for <see cref="CompactionCoordinator"/>.</summary>
public sealed class CompactionDependencies
{
    public required Wait.Cli.Config.CompactionConfig Config { get; init; }
    public required Wait.Cli.Dialect.IAcpDialect Dialect { get; init; }
    public required Wait.Cli.Config.ModelCatalog Catalog { get; init; }
    public required IModelClient Router { get; init; }
    public required Wait.Cli.Transport.TraceLogger Trace { get; init; }
    public required TimeProvider Time { get; init; }
    public required SessionStore Store { get; init; }
    public required ISessionHostSink Host { get; init; }
    public required SessionContextState State { get; init; }
    public required string SessionId { get; init; }
    public required Func<ResolvedModel?> CurrentModel { get; init; }
    public required Func<string?> CurrentEffort { get; init; }
    public required Func<long> SystemEstimateTokens { get; init; }
    public required Func<long> ToolsEstimateTokens { get; init; }
    public required Func<IReadOnlyList<ChatMessage>> BuildViewMessages { get; init; }
    public required Func<long> EstimateContextTokens { get; init; }
    public required Func<bool, CancellationToken, Task> SendUsageUpdateAsync { get; init; }
    public required Action MarkActivity { get; init; }
    public required Func<bool> IsTurnActive { get; init; }
    public required Func<bool> IsDisposed { get; init; }
    public required ReductionPlanner Planner { get; init; }
    public required CacheAwareGate Gate { get; init; }
}
