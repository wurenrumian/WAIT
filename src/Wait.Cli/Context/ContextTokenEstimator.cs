using Wait.Cli.Providers;

namespace Wait.Cli.Context;

/// <summary>
/// Provider-usage anchor captured for one model request. PromptTokens is the provider-reported
/// input side (input + cacheRead + cacheWrite, excluding output); LastMessageId + ViewCount locate the
/// anchored prefix in the replayed message view; ContextEpoch invalidates the anchor after any
/// compaction, reduction, image eviction or model/system change.
/// </summary>
public sealed record UsageAnchor(
    long PromptTokens,
    string? LastMessageId,
    int ViewCount,
    int ContextEpoch,
    long SystemAndToolsTokens);

/// <summary>
/// Estimates the current prompt/context token count. Prefers the latest provider usage anchor plus
/// heuristic estimates for messages appended after it (and any system/tools delta); falls back to
/// the full heuristic estimate when no valid anchor exists.
/// </summary>
public static class ContextTokenEstimator
{
    public static UsageAnchor? TryCreateAnchor(
        long inputTokens,
        long cacheReadTokens,
        long cacheWriteTokens,
        string? lastMessageId,
        int viewCount,
        int contextEpoch,
        long systemAndToolsTokens)
    {
        var promptTokens = inputTokens + cacheReadTokens + cacheWriteTokens;
        if (promptTokens <= 0)
        {
            return null;
        }

        return new UsageAnchor(promptTokens, lastMessageId, viewCount, contextEpoch, systemAndToolsTokens);
    }

    public static long Estimate(
        IReadOnlyList<ChatMessage> view,
        string? systemPrompt,
        long toolsTokens,
        UsageAnchor? anchor,
        int currentEpoch)
    {
        var systemAndTools = TokenEstimator.Estimate(systemPrompt) + Math.Max(0, toolsTokens);
        var fallback = TokenEstimator.EstimateMessages(view, systemPrompt) + Math.Max(0, toolsTokens);
        if (anchor is null
            || anchor.PromptTokens <= 0
            || anchor.ContextEpoch != currentEpoch
            || anchor.ViewCount <= 0
            || anchor.ViewCount > view.Count)
        {
            return fallback;
        }

        var anchorIndex = anchor.ViewCount - 1;
        if (!string.Equals(view[anchorIndex].Id, anchor.LastMessageId, StringComparison.Ordinal))
        {
            return fallback;
        }

        long delta = 0;
        for (var i = anchor.ViewCount; i < view.Count; i++)
        {
            delta += TokenEstimator.EstimateMessage(view[i]);
        }

        var estimate = anchor.PromptTokens + delta + (systemAndTools - anchor.SystemAndToolsTokens);
        return Math.Max(0, estimate);
    }
}
