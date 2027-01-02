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
    bool NeedsSyntheticAssistant,
    IReadOnlyList<SessionMissingToolResult>? DanglingToolExecutions = null)
{
    public IReadOnlyList<SessionMissingToolResult> Dangling => DanglingToolExecutions ?? [];

    public bool NeedsRepair =>
        MissingToolResults.Count > 0 || NeedsSyntheticAssistant || (DanglingToolExecutions?.Count ?? 0) > 0;

    public static SessionRepairPlan None { get; } = new([], [], false, []);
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

    /// <summary>Returns accepted run ids that never received a terminal record.</summary>
    public static IReadOnlyList<string> FindInterruptedRunIds(IReadOnlyList<SessionLogEntry> entries)
    {
        var acceptedOrder = new List<string>();
        var acceptedSet = new HashSet<string>(StringComparer.Ordinal);
        var terminated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Type == SessionEventTypes.RunBatch && entry.Runs is { Count: > 0 } runs)
            {
                foreach (var run in runs)
                {
                    if (!string.IsNullOrEmpty(run.RunId) && acceptedSet.Add(run.RunId))
                    {
                        acceptedOrder.Add(run.RunId);
                    }
                }
            }
            else if (entry.Type == SessionEventTypes.RunTerminal && !string.IsNullOrEmpty(entry.RunId))
            {
                terminated.Add(entry.RunId);
            }
        }

        if (acceptedOrder.Count == 0)
        {
            return [];
        }

        var unclosed = new List<string>();
        foreach (var runId in acceptedOrder)
        {
            if (!terminated.Contains(runId))
            {
                unclosed.Add(runId);
            }
        }

        return unclosed;
    }

    /// <summary>
    /// Load-time reconciliation for subagent run facts: an accepted run without a terminal record
    /// (process died mid-run) is marked interrupted once, without re-dispatching it.
    /// </summary>
    public static IReadOnlyList<string> CloseInterruptedRuns(SessionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var accepted = new Dictionary<string, (string BatchId, string TurnId, SessionRunRef Run)>(StringComparer.Ordinal);
        var order = new List<string>();
        var terminated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in store.SnapshotEntries())
        {
            if (entry.Type == SessionEventTypes.RunBatch && entry.Runs is { Count: > 0 } runs)
            {
                foreach (var run in runs)
                {
                    if (string.IsNullOrEmpty(run.RunId) || !accepted.TryAdd(run.RunId, (entry.BatchId ?? string.Empty, entry.TurnId ?? string.Empty, run)))
                    {
                        continue;
                    }

                    order.Add(run.RunId);
                }
            }
            else if (entry.Type == SessionEventTypes.RunTerminal && !string.IsNullOrEmpty(entry.RunId))
            {
                terminated.Add(entry.RunId);
            }
        }

        var appended = new List<string>();
        foreach (var runId in order)
        {
            if (terminated.Contains(runId))
            {
                continue;
            }

            var (batchId, turnId, run) = accepted[runId];
            store.AppendRunTerminal(new RunSnapshot
            {
                RunId = runId,
                BatchId = batchId,
                TurnId = turnId,
                Name = run.Name,
                Agent = run.Agent,
                State = RunState.Interrupted,
                Reason = "process_interrupted",
                Error = "process exited before the run terminal was recorded",
            });
            appended.Add(runId);
        }

        return appended;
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
        var missingIds = new HashSet<string>(StringComparer.Ordinal);
        var missingCallIds = new HashSet<string>(StringComparer.Ordinal);
        var processedAssistants = new HashSet<int>();
        var needsAssistant = false;
        var lastMessage = entries[lastMessageIndex];
        var role = lastMessage.Role ?? string.Empty;

        void AddMissing(SessionMissingToolResult call)
        {
            if (string.IsNullOrEmpty(call.ToolCallId) || !missingIds.Add(call.ToolCallId))
            {
                return;
            }

            missing.Add(call);
            missingCallIds.Add(call.ToolCallId);
            issues.Add(new SessionRepairIssue(
                "missing_tool_result",
                $"unfinished turn: missing tool_result for call '{call.ToolCallId}' ({call.ToolName})",
                call.ToolCallId,
                call.ToolName));
        }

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
                    AddMissing(call);
                }

                needsAssistant = true;
            }

            processedAssistants.Add(lastMessageIndex);
        }
        else if (IsToolResultRole(role))
        {
            var assistantIndex = FindPreviousAssistant(entries, lastMessageIndex);
            if (assistantIndex >= 0)
            {
                processedAssistants.Add(assistantIndex);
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
                        AddMissing(call);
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

        // Active history starts at the latest compaction's kept boundary; compacted-away entries
        // are excluded from pairing analysis.
        var boundary = SessionCompactionBoundary.Resolve(entries, requireCompactionId: false);
        var activeStart = boundary.FirstKeptIndex >= 0 ? boundary.FirstKeptIndex : 0;
        var compactedIds = boundary.Compaction?.TargetEventIds is { Count: > 0 } targets
            ? new HashSet<string>(targets, StringComparer.Ordinal)
            : null;

        // Precompute tool_result positions once so history scans are O(N) instead of O(N^2).
        var resultIndexes = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = activeStart; i < entries.Count; i++)
        {
            var candidate = entries[i];
            if (candidate.Type != SessionEventTypes.Message
                || !IsToolResultRole(candidate.Role)
                || string.IsNullOrEmpty(candidate.ToolCallId))
            {
                continue;
            }

            if (!resultIndexes.TryGetValue(candidate.ToolCallId, out var positions))
            {
                positions = [];
                resultIndexes[candidate.ToolCallId] = positions;
            }

            positions.Add(i);
        }

        // For each index, the first later message entry that is not a tool result (block boundary).
        var blockEnds = new int[entries.Count];
        var nextNonToolResult = entries.Count;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            blockEnds[i] = nextNonToolResult;
            var candidate = entries[i];
            if (candidate.Type == SessionEventTypes.Message && !IsToolResultRole(candidate.Role))
            {
                nextNonToolResult = i;
            }
        }

        // Scan the whole active history: an assistant tool_call missing its tool_result in the
        // middle of the log must be reported, not just the tail.
        for (var i = activeStart; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Type != SessionEventTypes.Message || !IsRole(entry.Role, "assistant"))
            {
                continue;
            }

            if (processedAssistants.Contains(i)
                || (compactedIds is not null && compactedIds.Contains(entry.Id)))
            {
                continue;
            }

            var calls = CollectToolCalls(entry);
            if (calls.Count == 0)
            {
                continue;
            }

            var blockEnd = blockEnds[i];
            foreach (var call in calls)
            {
                if (string.IsNullOrEmpty(call.ToolCallId)
                    || HasResultInRange(resultIndexes, call.ToolCallId, i, blockEnd))
                {
                    continue;
                }

                // Mid-history gaps cannot be repaired in place append-only; report them without
                // synthesizing an out-of-order tool_result.
                var key = "history:" + call.ToolCallId;
                if (missingIds.Add(key))
                {
                    issues.Add(new SessionRepairIssue(
                        "missing_tool_result",
                        $"unfinished turn: missing tool_result for call '{call.ToolCallId}' ({call.ToolName})",
                        call.ToolCallId,
                        call.ToolName));
                }
            }
        }

        // A recorded tool_execution_start with no matching tool_result anywhere after it also
        // indicates an interrupted tool call. Carry it in the plan so check --fix converges.
        var dangling = new List<SessionMissingToolResult>();
        var danglingSeen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = activeStart; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Type != SessionEventTypes.ToolExecutionStart || string.IsNullOrEmpty(entry.ToolCallId))
            {
                continue;
            }

            var hasResult = resultIndexes.TryGetValue(entry.ToolCallId, out var positions)
                && positions[^1] > i;

            if (hasResult
                || missingCallIds.Contains(entry.ToolCallId)
                || !danglingSeen.Add(entry.ToolCallId))
            {
                continue;
            }

            var toolName = string.IsNullOrEmpty(entry.ToolName) ? "unknown" : entry.ToolName;
            dangling.Add(new SessionMissingToolResult(entry.ToolCallId, toolName));
            issues.Add(new SessionRepairIssue(
                "dangling_tool_execution_start",
                $"unfinished tool execution: '{entry.ToolName ?? "unknown"}' call '{entry.ToolCallId}' has no tool_result",
                entry.ToolCallId,
                entry.ToolName));
        }

        return new SessionRepairPlan(issues, missing, needsAssistant, dangling);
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
        var handledCallIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var missing in plan.MissingToolResults)
        {
            if (!string.IsNullOrEmpty(missing.ToolCallId))
            {
                handledCallIds.Add(missing.ToolCallId);
            }
        }

        var danglingRepaired = false;
        foreach (var dangling in plan.Dangling)
        {
            if (string.IsNullOrEmpty(dangling.ToolCallId) || !handledCallIds.Add(dangling.ToolCallId))
            {
                continue;
            }

            var toolName = string.IsNullOrEmpty(dangling.ToolName) ? "unknown" : dangling.ToolName;
            var assistantId = store.AppendAssistantMessage(
                null,
                toolCalls:
                [
                    new SessionToolCall
                    {
                        CallId = dangling.ToolCallId,
                        Name = toolName,
                        ArgumentsJson = "{}",
                    },
                ],
                stopReason: "toolUse");
            added.Add(assistantId);
            actions.Add($"synthetic assistant tool_call for dangling execution {dangling.ToolCallId} ({toolName})");

            var entryId = store.AppendToolResult(
                dangling.ToolCallId,
                toolName,
                InterruptedToolOutput,
                isError: true);
            added.Add(entryId);
            actions.Add($"synthetic tool_result for {dangling.ToolCallId} ({toolName})");
            danglingRepaired = true;
        }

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

        if (plan.NeedsSyntheticAssistant || danglingRepaired)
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

    private static bool HasResultInRange(
        Dictionary<string, List<int>> resultIndexes,
        string callId,
        int afterExclusive,
        int beforeExclusive)
    {
        if (!resultIndexes.TryGetValue(callId, out var positions))
        {
            return false;
        }

        foreach (var position in positions)
        {
            if (position > afterExclusive && position < beforeExclusive)
            {
                return true;
            }
        }

        return false;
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
            if (entry.Type != SessionEventTypes.Message)
            {
                continue;
            }

            // A user message starts a new turn: never attribute a later tool_result to the
            // previous turn's assistant message.
            if (IsRole(entry.Role, "user"))
            {
                return -1;
            }

            if (IsRole(entry.Role, "assistant"))
            {
                return i;
            }
        }

        return -1;
    }
}
