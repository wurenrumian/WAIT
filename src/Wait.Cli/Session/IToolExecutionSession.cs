using Wait.Cli.Tools;

namespace Wait.Cli.Session;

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

    void RecordToolStart(SessionToolCall toolCall, string? command, string? path);

    Task RecordToolResultAsync(SessionToolCall toolCall, ToolResult result, CancellationToken ct);

    IReadOnlyList<string> GetWrittenToolResultCallIds(int entriesBefore);

    CompactRequestResult RequestCompact(CompactRequestArgs request);
}
