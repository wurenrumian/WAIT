using Wait.Cli.Providers;

namespace Wait.Cli.Context;

/// <summary>
/// Chosen compaction cut over the conversation view. <see cref="FirstKeptIndex"/> is the index of
/// the first message kept verbatim: messages <c>[0..FirstKeptIndex)</c> are summarized and
/// <c>[FirstKeptIndex..n)</c> stay in the tail.
/// </summary>
public sealed record CompactionCut(int FirstKeptIndex, bool IsSplitTurn, int TurnStartIndex);

/// <summary>
/// Pure cut-point planning for compaction. Cut indexes always start at a User message or an
/// Assistant message (an assistant's following tool results stay together in the kept tail).
/// Tool result messages and System messages are never valid cut starts, and no cut may separate an
/// assistant <c>tool_use</c> from its <c>tool_result</c> messages.
/// </summary>
public static class CompactionPlanner
{
    /// <summary>Prompt fragment used when summarizing the earlier part of a split turn.</summary>
    public const string SplitTurnInstruction =
        "Summarize the earlier part of the current turn, before the retained tail, so it can be replaced by this summary.";

    /// <summary>
    /// Returns every index <c>k</c> in <c>(0, messages.Count)</c> where the conversation may be cut:
    /// <c>messages[k]</c> is a User or Assistant message and the prefix <c>[0..k)</c> ends on a
    /// complete boundary (no assistant <c>tool_use</c> is separated from its tool results).
    /// </summary>
    public static IReadOnlyList<int> FindValidCutPoints(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var cuts = new List<int>();
        for (var k = 1; k < messages.Count; k++)
        {
            var message = messages[k];
            if (message is null)
            {
                continue;
            }

            if (message.Role is not (ChatRole.User or ChatRole.Assistant))
            {
                continue;
            }

            if (!IsPrefixToolSafe(messages, k))
            {
                continue;
            }

            cuts.Add(k);
        }

        return cuts;
    }

    /// <summary>
    /// Chooses a cut keeping the newest messages within <paramref name="keepRecentTokens"/>.
    /// The newest valid group is always kept even when it alone exceeds the budget. Returns null
    /// when there is no valid cut point (nothing can be summarized without breaking the tail).
    /// </summary>
    public static CompactionCut? PlanCut(IReadOnlyList<ChatMessage> messages, long keepRecentTokens)
        => PlanCut(messages, keepRecentTokens, static m => TokenEstimator.EstimateMessage(m));

    /// <summary>Overload with an explicit per-message token estimator (tests / custom accounting).</summary>
    public static CompactionCut? PlanCut(
        IReadOnlyList<ChatMessage> messages,
        long keepRecentTokens,
        Func<ChatMessage, long> tokenEstimator)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tokenEstimator);

        if (messages.Count < 2)
        {
            return null;
        }

        var cuts = FindValidCutPoints(messages);
        if (cuts.Count == 0)
        {
            return null;
        }

        var suffix = new long[messages.Count + 1];
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var message = messages[i];
            var tokens = message is null ? 0 : Math.Max(0, tokenEstimator(message));
            suffix[i] = suffix[i + 1] + tokens;
        }

        // Keep the newest valid group unconditionally, then extend into older groups while the
        // kept tail still fits the budget.
        var keep = Math.Max(0, keepRecentTokens);
        var chosen = cuts[^1];
        for (var i = cuts.Count - 2; i >= 0; i--)
        {
            var candidate = cuts[i];
            if (suffix[candidate] > keep)
            {
                break;
            }

            chosen = candidate;
        }

        if (chosen <= 0 || chosen >= messages.Count)
        {
            return null;
        }

        var isSplit = messages[chosen].Role != ChatRole.User;
        var turnStart = isSplit ? FindTurnStartIndex(messages, chosen) : chosen;
        if (turnStart < 0)
        {
            isSplit = false;
        }

        return new CompactionCut(chosen, isSplit, turnStart);
    }

    /// <summary>Index of the nearest User message strictly before <paramref name="cutIndex"/>, or -1.</summary>
    public static int FindTurnStartIndex(IReadOnlyList<ChatMessage> messages, int cutIndex)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var start = Math.Min(cutIndex, messages.Count) - 1;
        for (var i = start; i >= 0; i--)
        {
            if (messages[i]?.Role == ChatRole.User)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsPrefixToolSafe(IReadOnlyList<ChatMessage> messages, int cut)
    {
        var last = messages[cut - 1];
        if (last is null)
        {
            return true;
        }

        if (last.Role == ChatRole.Tool)
        {
            var j = cut - 1;
            while (j >= 0 && messages[j]?.Role == ChatRole.Tool)
            {
                j--;
            }

            if (j < 0)
            {
                return false;
            }

            var assistant = messages[j];
            if (assistant is null || assistant.Role != ChatRole.Assistant)
            {
                return false;
            }

            var expected = new HashSet<string>(StringComparer.Ordinal);
            var hasToolUse = false;
            foreach (var part in assistant.Parts)
            {
                if (part is ToolUsePart toolUse)
                {
                    hasToolUse = true;
                    if (!string.IsNullOrEmpty(toolUse.CallId))
                    {
                        expected.Add(toolUse.CallId);
                    }
                }
            }

            if (!hasToolUse)
            {
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var t = j + 1; t < cut; t++)
            {
                var toolMessage = messages[t];
                if (toolMessage is null)
                {
                    continue;
                }

                foreach (var part in toolMessage.Parts)
                {
                    if (part is ToolResultPart result && !string.IsNullOrEmpty(result.CallId))
                    {
                        seen.Add(result.CallId);
                    }
                }
            }

            foreach (var callId in expected)
            {
                if (!seen.Contains(callId))
                {
                    return false;
                }
            }

            return true;
        }

        if (last.Role == ChatRole.Assistant)
        {
            foreach (var part in last.Parts)
            {
                if (part is ToolUsePart)
                {
                    // Its tool results would land in the kept tail; refuse to split the exchange.
                    return false;
                }
            }
        }

        return true;
    }
}
