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
    /// <summary>
    /// Builds an anchor from the normalized total input (cache tokens are already included). The
    /// anchor only covers the input side; output tokens are counted as appended messages.
    /// </summary>
    public static UsageAnchor? TryCreateAnchor(
        long normalizedInputTokens,
        string? lastMessageId,
        int viewCount,
        int contextEpoch,
        long systemAndToolsTokens)
    {
        if (normalizedInputTokens <= 0)
        {
            return null;
        }

        return new UsageAnchor(normalizedInputTokens, lastMessageId, viewCount, contextEpoch, systemAndToolsTokens);
    }

    public static long Estimate(
        IReadOnlyList<ChatMessage> view,
        string? systemPrompt,
        long toolsTokens,
        UsageAnchor? anchor,
        int currentEpoch)
    {
        return Estimate(view, TokenEstimator.Estimate(systemPrompt), toolsTokens, anchor, currentEpoch);
    }

    /// <summary>Same as the string overload, with a precomputed system-prompt token estimate.</summary>
    public static long Estimate(
        IReadOnlyList<ChatMessage> view,
        long systemTokens,
        long toolsTokens,
        UsageAnchor? anchor,
        int currentEpoch)
    {
        var systemAndTools = Math.Max(0, systemTokens) + Math.Max(0, toolsTokens);
        if (anchor is null
            || anchor.PromptTokens <= 0
            || anchor.ContextEpoch != currentEpoch
            || anchor.ViewCount <= 0
            || anchor.ViewCount > view.Count
            || !string.Equals(view[anchor.ViewCount - 1].Id, anchor.LastMessageId, StringComparison.Ordinal))
        {
            return systemAndTools + TokenEstimator.EstimateMessages(view);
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
