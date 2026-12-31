using Wait.Cli.Context;
using Wait.Cli.Dialect;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

/// <summary>Routes local slash commands (/model, /context, /shake, /compact) handled in-process.</summary>
public interface ISlashCommandRouter
{
    Task<bool> TryHandleAsync(string userText, SlashCommandContext ctx, CancellationToken ct);
}

/// <summary>Per-turn ports and session state needed by <see cref="ISlashCommandRouter"/>.</summary>
public sealed class SlashCommandContext
{
    public required string SessionId { get; init; }
    public required IAcpDialect Dialect { get; init; }
    public required Func<string> CurrentModelId { get; init; }
    public required Func<string, bool> TryApplyModel { get; init; }
    public required Func<string> BuildContextReport { get; init; }
    public required Func<IReadOnlyList<ChatMessage>> BuildViewMessages { get; init; }
    public required IReadOnlyList<ReductionEntry> ExistingReductions { get; init; }
    public required Func<IReadOnlyList<ChatMessage>, IReadOnlyList<ReductionEntry>, ShakeMode, long, IReadOnlyList<ReductionEntry>> PlanShake { get; init; }
    public required Action<IReadOnlyList<ReductionEntry>> ApplyReductions { get; init; }
    public required long SystemEstimateTokens { get; init; }
    public required Func<bool, CancellationToken, Task> SendUsageUpdateAsync { get; init; }
    public required Func<string, CancellationToken, Task> SendTextAsync { get; init; }
    public required Func<string?, CancellationToken, Task<string?>> CompactAsync { get; init; }
}
