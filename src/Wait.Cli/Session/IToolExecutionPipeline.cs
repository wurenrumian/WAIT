using System.Text.Json;
using Wait.Cli.Providers;
using Wait.Cli.Tools;

namespace Wait.Cli.Session;

/// <summary>Result of executing one model tool call or code-mode sub tool call.</summary>
public sealed record ToolExecutionOutcome(
    string Output,
    bool IsError = false,
    IReadOnlyList<ImagePart>? Images = null,
    string? Title = null,
    string? Kind = null,
    IReadOnlyList<ToolLocation>? Locations = null,
    JsonElement? RawOutput = null,
    IReadOnlyList<ToolDiff>? Diffs = null)
{
    public ToolResult ToToolResult() => new(
        Output,
        IsError,
        Images,
        Title,
        Kind,
        Locations,
        RawOutput,
        Diffs);
}

/// <summary>
/// Executes model tool calls (permission check, ACP updates, store tool_result) and code-mode
/// sub tool calls. Extracted from <see cref="SessionRuntime"/> so the turn loop only orchestrates.
/// </summary>
public interface IToolExecutionPipeline
{
    Task<ToolExecutionOutcome> ExecuteAsync(SessionToolCall toolCall, CancellationToken ct);

    Task<ToolExecutionOutcome> ExecuteSubToolAsync(string toolName, JsonElement args, CancellationToken ct);

    /// <summary>
    /// Writes synthetic cancelled tool_results for every call without a persisted result yet, so
    /// the next model request keeps valid tool_use/tool_result pairing.
    /// </summary>
    Task SynthesizeCancelledResultsAsync(IReadOnlyList<SessionToolCall> calls, int entriesBefore);
}

/// <summary>
/// Per-session side effects required by <see cref="ToolExecutionPipeline"/>. Implemented by
/// <see cref="SessionRuntime"/> in production and by a fake in pure unit tests.
/// </summary>
public interface IToolExecutionSession
{
    string SessionId { get; }

    string Cwd { get; }

    string LogsDirectory { get; }

    bool ForceAsk(string action);

    void MarkActivity();

    void AddPendingToolCall(string callId, string toolName);

    void RemovePendingToolCall(string callId);

    void AppendToolExecutionStart(
        string callId,
        string toolName,
        long startedAt,
        string? command,
        string? path);

    void AppendToolResult(
        string callId,
        string toolName,
        string output,
        bool isError,
        IReadOnlyList<ImagePart>? images);

    int SnapshotEntryCount();

    IReadOnlyList<string> GetWrittenToolResultCallIds(int entriesBefore);

    Task SendUsageUpdateAsync(bool useEstimate, CancellationToken ct);

    CompactRequestResult RequestCompact(CompactRequestArgs request);
}
