using Wait.Cli.Context;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

/// <summary>
/// Session-side port implementation consumed by <see cref="ToolExecutionPipeline"/>: persists
/// tool starts/results and tracks pending tool calls without the pipeline touching the store.
/// </summary>
public sealed partial class SessionRuntime
{
    string IToolExecutionSession.SessionId => SessionId;

    string IToolExecutionSession.Cwd => Cwd;

    string IToolExecutionSession.LogsDirectory => _overflow.LogsDirectory;

    bool IToolExecutionSession.ForceAsk(string action) => ForceAsk(action);

    void IToolExecutionSession.MarkActivity() => MarkActivity();

    void IToolExecutionSession.AddPendingToolCall(string callId, string toolName) =>
        _pendingToolCalls[callId] = toolName;

    void IToolExecutionSession.RemovePendingToolCall(string callId) =>
        _pendingToolCalls.TryRemove(callId, out _);

    void IToolExecutionSession.AppendToolExecutionStart(
        string callId,
        string toolName,
        long startedAt,
        string? command,
        string? path) =>
        _store.AppendToolExecutionStart(callId, toolName, startedAt, command, path);

    void IToolExecutionSession.AppendToolResult(
        string callId,
        string toolName,
        string output,
        bool isError,
        IReadOnlyList<ImagePart>? images) =>
        _store.AppendToolResult(callId, toolName, output, isError, images);

    int IToolExecutionSession.SnapshotEntryCount() => _store.SnapshotEntries().Length;

    IReadOnlyList<string> IToolExecutionSession.GetWrittenToolResultCallIds(int entriesBefore)
    {
        var entries = _store.SnapshotEntries();
        var written = new List<string>();
        for (var i = entriesBefore; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Type == SessionEventTypes.Message
                && string.Equals(entry.Role, "toolResult", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(entry.ToolCallId))
            {
                written.Add(entry.ToolCallId);
            }
        }

        return written;
    }

    Task IToolExecutionSession.SendUsageUpdateAsync(bool useEstimate, CancellationToken ct) =>
        SendUsageUpdateAsync(ct, useEstimate);

    private static PendingToolCall EnsureCall(List<PendingToolCall> calls, int index)
    {
        while (calls.Count <= index)
        {
            calls.Add(new PendingToolCall { Index = calls.Count });
        }

        return calls[index];
    }

    private static string TruncateTitle(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        return max <= 1
            ? SessionFormat.SafePrefix(text, max)
            : SessionFormat.SafePrefix(text, max - 1) + "…";
    }
}
