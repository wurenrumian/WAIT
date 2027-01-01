using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Tools;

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

    CompactRequestResult IToolExecutionSession.RequestCompact(CompactRequestArgs request)
    {
        if (_agentCompactionRequested)
        {
            return new CompactRequestResult(false, "Compaction was already requested in this turn; continue with the current context.");
        }

        if (_model is null)
        {
            return new CompactRequestResult(false, "No model is selected; cannot compact.");
        }

        _agentCompactionRequested = true;

        // Don't let the agent spend a summary call when context usage is low: compaction is for
        // freeing meaningful space, not a ritual. Refuse below half the auto-compact trigger and
        // tell the model to continue with the current context.
        var compactionConfig = _svc.Config.Compaction!;
        var model = _model;
        if (model.ContextWindow > 0)
        {
            var trigger = compactionConfig.TriggerTokens(model.ContextWindow);
            var ratio = Math.Clamp(compactionConfig.AgentCompactMinRatio, 0, 1);
            var minimum = (long)Math.Floor(trigger * ratio);
            var used = EstimateCurrentContextTokens();
            if (used < minimum)
            {
                var percent = (int)Math.Round(used * 100.0 / model.ContextWindow);
                var ratioPercent = (int)Math.Round(ratio * 100);
                return new CompactRequestResult(
                    true,
                    $"Compaction skipped: context usage is {used}/{model.ContextWindow} tokens ({percent}%), below the {ratioPercent}% threshold of the auto-compact trigger ({trigger} tokens). "
                    + "Continue working with the current context; call compact again in a later turn if usage grows.");
            }
        }

        _pendingAgentCompaction = new CompactionOptions(
            Focus: string.IsNullOrWhiteSpace(request.Focus) ? null : request.Focus.Trim(),
            Keep: request.Keep is { Count: > 0 } ? request.Keep : null,
            ForNext: string.IsNullOrWhiteSpace(request.ForNext) ? null : request.ForNext.Trim(),
            Notes: string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim());
        var notesHint = _pendingAgentCompaction.Notes is not null
            ? " Your notes will be preserved verbatim after the summary."
            : string.Empty;
        return new CompactRequestResult(
            true,
            "Compaction requested: earlier turns will be summarized before your next model step; recent messages stay intact." + notesHint);
    }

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
