namespace Wait.Cli.Session;

/// <summary>One problem found in the tail of a session log (unfinished turn / dangling tool).</summary>
public sealed record SessionRepairIssue(
    string Kind,
    string Message,
    string? ToolCallId = null,
    string? ToolName = null);

/// <summary>A tool call from the unfinished assistant message that has no matching tool result.</summary>
public sealed record SessionMissingToolResult(string ToolCallId, string ToolName);

/// <summary>Pure analysis of a session log tail; does not modify the store.</summary>
public sealed record SessionRepairPlan(
    IReadOnlyList<SessionRepairIssue> Issues,
    IReadOnlyList<SessionMissingToolResult> MissingToolResults,
    bool NeedsSyntheticAssistant)
{
    public bool NeedsRepair => MissingToolResults.Count > 0 || NeedsSyntheticAssistant;

    public static SessionRepairPlan None { get; } = new([], [], false);
}

/// <summary>Outcome of <see cref="SessionRepair.RepairIfNeeded"/>.</summary>
public sealed record SessionRepairResult(
    bool NeededRepair,
    bool Repaired,
    IReadOnlyList<string> AddedEntryIds,
    IReadOnlyList<string> Actions,
    IReadOnlyList<SessionRepairIssue> Issues);

/// <summary>
/// Append-only repair for turns interrupted by a process exit/crash. Detects an unfinished tail
/// (unanswered user/toolResult, assistant tool calls without results, or dangling
/// tool_execution_start entries) and appends synthetic tool results plus a terminating aborted
/// assistant message so tool_use/tool_result pairing stays valid. Idempotent: a repaired log
/// ends with an assistant message and re-analysis reports no repair needed.
/// </summary>
public static class SessionRepair
{
    public const string InterruptedToolOutput = "[Tool execution interrupted by process exit]";
    public const string AbortedAssistantText = "[Previous w8 process exited before completing the turn.]";
    public const string AbortedStopReason = "aborted";

    public static SessionRepairPlan Analyze(SessionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return Analyze(store.SnapshotEntries());
    }

    public static IReadOnlyList<string> FindIssues(SessionStore store)
    {
        var plan = Analyze(store);
        return plan.Issues.Count == 0
            ? []
            : plan.Issues.Select(static issue => issue.Message).ToArray();
    }

    public static SessionRepairPlan Analyze(IReadOnlyList<SessionLogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var lastMessageIndex = -1;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i].Type == SessionEventTypes.Message)
            {
                lastMessageIndex = i;
                break;
            }
        }

        if (lastMessageIndex < 0)
        {
            return SessionRepairPlan.None;
        }

        var issues = new List<SessionRepairIssue>();
        var missing = new List<SessionMissingToolResult>();
        var needsAssistant = false;
        var lastMessage = entries[lastMessageIndex];
        var role = lastMessage.Role ?? string.Empty;

        if (IsRole(role, "user"))
        {
            issues.Add(new SessionRepairIssue(
                "unfinished_user",
                $"unfinished turn: user message '{lastMessage.Id}' has no assistant reply"));
            needsAssistant = true;
        }
        else if (IsRole(role, "assistant"))
        {
            var calls = CollectToolCalls(lastMessage);
            if (calls.Count > 0)
            {
                foreach (var call in calls)
                {
                    missing.Add(call);
                    issues.Add(new SessionRepairIssue(
                        "missing_tool_result",
                        $"unfinished turn: missing tool_result for call '{call.ToolCallId}' ({call.ToolName})",
                        call.ToolCallId,
                        call.ToolName));
                }

                needsAssistant = true;
            }
        }
        else if (IsToolResultRole(role))
        {
            var assistantIndex = FindPreviousAssistant(entries, lastMessageIndex);
            if (assistantIndex >= 0)
            {
                var calls = CollectToolCalls(entries[assistantIndex]);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var i = assistantIndex + 1; i < entries.Count; i++)
                {
                    var candidate = entries[i];
                    if (candidate.Type == SessionEventTypes.Message
                        && IsToolResultRole(candidate.Role)
                        && !string.IsNullOrEmpty(candidate.ToolCallId))
                    {
                        seen.Add(candidate.ToolCallId);
                    }
                }

                foreach (var call in calls)
                {
                    if (!seen.Contains(call.ToolCallId))
                    {
                        missing.Add(call);
                        issues.Add(new SessionRepairIssue(
                            "missing_tool_result",
                            $"unfinished turn: missing tool_result for call '{call.ToolCallId}' ({call.ToolName})",
                            call.ToolCallId,
                            call.ToolName));
                    }
                }
            }

            issues.Add(new SessionRepairIssue(
                "unanswered_tool_result",
                "unfinished turn: tool result was not followed by an assistant reply",
                lastMessage.ToolCallId,
                lastMessage.ToolName));
            needsAssistant = true;
        }

        // A recorded tool_execution_start with no matching tool_result anywhere after it also
        // indicates an interrupted tool call. Only report it separately when the assistant-tail
        // analysis above did not already capture the same call id.
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Type != SessionEventTypes.ToolExecutionStart || string.IsNullOrEmpty(entry.ToolCallId))
            {
                continue;
            }

            var hasResult = false;
            for (var j = i + 1; j < entries.Count; j++)
            {
                var candidate = entries[j];
                if (candidate.Type == SessionEventTypes.Message
                    && IsToolResultRole(candidate.Role)
                    && string.Equals(candidate.ToolCallId, entry.ToolCallId, StringComparison.Ordinal))
                {
                    hasResult = true;
                    break;
                }
            }

            if (!hasResult && !missing.Any(m => string.Equals(m.ToolCallId, entry.ToolCallId, StringComparison.Ordinal)))
            {
                issues.Add(new SessionRepairIssue(
                    "dangling_tool_execution_start",
                    $"unfinished tool execution: '{entry.ToolName ?? "unknown"}' call '{entry.ToolCallId}' has no tool_result",
                    entry.ToolCallId,
                    entry.ToolName));
            }
        }

        return new SessionRepairPlan(issues, missing, needsAssistant);
    }

    /// <summary>
    /// Appends synthetic results/assistant message for an unfinished tail. Returns Repaired=false
    /// when the log tail is already complete (including the second call after a repair).
    /// </summary>
    public static SessionRepairResult RepairIfNeeded(SessionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var plan = Analyze(store);
        if (!plan.NeedsRepair)
        {
            return new SessionRepairResult(false, false, [], [], plan.Issues);
        }

        var added = new List<string>();
        var actions = new List<string>();
        foreach (var missing in plan.MissingToolResults)
        {
            var toolName = string.IsNullOrEmpty(missing.ToolName) ? "unknown" : missing.ToolName;
            var entryId = store.AppendToolResult(
                missing.ToolCallId,
                toolName,
                InterruptedToolOutput,
                isError: true);
            added.Add(entryId);
            actions.Add($"synthetic tool_result for {missing.ToolCallId} ({toolName})");
        }

        if (plan.NeedsSyntheticAssistant)
        {
            var entryId = store.AppendAssistantMessage(
                AbortedAssistantText,
                stopReason: AbortedStopReason);
            added.Add(entryId);
            actions.Add("synthetic assistant message (stopReason=aborted)");
        }

        store.Flush();
        return new SessionRepairResult(true, true, added, actions, plan.Issues);
    }

    private static bool IsRole(string? role, string expected) =>
        string.Equals(role, expected, StringComparison.OrdinalIgnoreCase);

    private static bool IsToolResultRole(string? role) =>
        IsRole(role, "toolResult") || IsRole(role, "tool");

    private static List<SessionMissingToolResult> CollectToolCalls(SessionLogEntry message)
    {
        var result = new List<SessionMissingToolResult>();
        if (message.Content is null)
        {
            return result;
        }

        foreach (var part in message.Content)
        {
            if ((string.Equals(part.Type, "toolCall", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(part.Type, "tool_use", StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrEmpty(part.Id))
            {
                result.Add(new SessionMissingToolResult(part.Id, part.Name ?? string.Empty));
            }
        }

        return result;
    }

    private static int FindPreviousAssistant(IReadOnlyList<SessionLogEntry> entries, int beforeIndex)
    {
        for (var i = beforeIndex - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (entry.Type == SessionEventTypes.Message && IsRole(entry.Role, "assistant"))
            {
                return i;
            }
        }

        return -1;
    }
}
