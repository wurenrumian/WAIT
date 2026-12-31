using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Providers;
using Wait.Cli.Session;

namespace Wait.Cli.Context;

public enum ShakeMode
{
    All,
    Elide,
    Images,
    Thinking,
}

/// <summary>
/// Pure in-memory automatic reduction plan. <see cref="OverflowContents"/> is aligned with
/// <see cref="Entries"/>; non-null slots are only written to the overflow store by
/// <see cref="ReductionPlanner.MaterializeOverflow"/> after the cache gate allows the rewrite.
/// </summary>
public sealed record AutoReductionPlan(
    IReadOnlyList<ReductionEntry> Entries,
    IReadOnlyList<string?> OverflowContents)
{
    public long TotalSavingsTokens
    {
        get
        {
            long total = 0;
            foreach (var entry in Entries)
            {
                total += Math.Max(0, entry.TokensBefore - entry.TokensAfter);
            }

            return total;
        }
    }
}

/// <summary>
/// Layer-3/4 reduction planner. Pure planning: raw messages are never modified; each planned
/// <see cref="ReductionEntry"/> targets one message and is appended to the session log.
/// </summary>
public sealed class ReductionPlanner
{
    private const long AutoProtectRecentTokens = 40000;
    private const long AutoMinSavingsTokens = CacheAwareGate.MinReductionSavingTokens;
    private const long PruneThresholdTokens = 2000;
    private const long AutoMinToolResultTokens = 50;
    private const string ElideReplacement = "[Uneventful result elided]";

    /// <summary>Tool-call arguments larger than this many UTF-8 bytes are folded in elide mode.</summary>
    public const int ToolArgsElideThresholdBytes = 2000;

    /// <summary>Fenced code blocks larger than this many UTF-8 bytes are folded in elide mode.</summary>
    public const int FenceElideThresholdBytes = 4000;

    /// <summary>Bytes kept at the head and tail of a folded fenced code block.</summary>
    public const int FenceKeepBytes = 1000;

    private const string CoveredContent = "content";
    private const string CoveredThinking = "thinking";
    private const string CoveredImages = "images";
    private const string CoveredToolArgs = "toolArgs";

    private readonly OverflowStore _overflow;
    private readonly double _evictionStep;

    public ReductionPlanner(WaitConfig config, OverflowStore overflow)
    {
        ArgumentNullException.ThrowIfNull(overflow);
        _overflow = overflow;
        _evictionStep = config?.Images?.EvictionStep ?? 0.25;
    }

    /// <summary>Manual <c>/shake</c> plan: bypasses the cache gate; respects recent-token protection.</summary>
    public IReadOnlyList<ReductionEntry> PlanShake(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ReductionEntry> existingReductions,
        ShakeMode mode,
        long protectRecentTokens = 20000)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(existingReductions);

        return PlanCore(
            messages,
            existingReductions,
            mode,
            Math.Max(0, protectRecentTokens),
            auto: false,
            materializeOverflow: true).Entries;
    }

    /// <summary>
    /// Automatic plan (caller already passed the cache gate or is near the limit): same strategy as
    /// <see cref="PlanShake"/>(All) with 40k protection, 20k minimum savings, and protected/small tool results skipped.
    /// </summary>
    public IReadOnlyList<ReductionEntry> PlanAuto(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ReductionEntry> existingReductions,
        long contextWindow,
        bool nearLimit)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(existingReductions);

        _ = contextWindow;
        _ = nearLimit;

        return PlanCore(
            messages,
            existingReductions,
            ShakeMode.All,
            AutoProtectRecentTokens,
            auto: true,
            materializeOverflow: true).Entries;
    }

    /// <summary>
    /// Pure in-memory automatic plan: identical selection/savings to <see cref="PlanAuto"/> but never
    /// writes overflow logs. The caller runs the cache gate first and then calls
    /// <see cref="MaterializeOverflow"/> only when the rewrite is allowed.
    /// </summary>
    public AutoReductionPlan ComputeAutoPlan(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ReductionEntry> existingReductions,
        long contextWindow,
        bool nearLimit)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(existingReductions);

        _ = contextWindow;
        _ = nearLimit;

        var (entries, overflows) = PlanCore(
            messages,
            existingReductions,
            ShakeMode.All,
            AutoProtectRecentTokens,
            auto: true,
            materializeOverflow: false);
        return new AutoReductionPlan(entries, overflows);
    }

    /// <summary>Writes the overflow payloads of a computed plan and returns the final entries.</summary>
    public IReadOnlyList<ReductionEntry> MaterializeOverflow(AutoReductionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Entries.Count == 0)
        {
            return [];
        }

        var result = new List<ReductionEntry>(plan.Entries.Count);
        for (var i = 0; i < plan.Entries.Count; i++)
        {
            var entry = plan.Entries[i];
            var content = i < plan.OverflowContents.Count ? plan.OverflowContents[i] : null;
            if (content is null)
            {
                result.Add(entry);
                continue;
            }

            var reference = _overflow.Write(content);
            result.Add(entry with
            {
                ReplacementRef = reference,
                ReplacementText = $"[Output stored at {reference} - use read to retrieve]",
            });
        }

        return result;
    }

    /// <summary>
    /// L2 image over-cap eviction as message-level <c>images</c> reductions. Messages already covered
    /// by an existing reduction are skipped.
    /// </summary>
    public IReadOnlyList<ReductionEntry> PlanImageEviction(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ReductionEntry> existingReductions,
        int maxImages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(existingReductions);

        var owners = new List<int>();
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            foreach (var part in message.Parts)
            {
                if (part is ImagePart)
                {
                    owners.Add(i);
                }
                else if (part is ToolResultPart { Images: { Count: > 0 } images })
                {
                    for (var k = 0; k < images.Count; k++)
                    {
                        owners.Add(i);
                    }
                }
            }
        }

        if (owners.Count == 0 || owners.Count <= maxImages)
        {
            return [];
        }

        var keep = ImagePipeline.ComputeKeep(maxImages, _evictionStep);
        var evictCount = owners.Count - keep;
        if (evictCount <= 0)
        {
            return [];
        }

        var covered = CollectCovered(existingReductions);
        var affected = new List<int>();
        var seenAffected = new HashSet<int>();
        for (var i = 0; i < evictCount; i++)
        {
            var messageIndex = owners[i];
            if (seenAffected.Add(messageIndex))
            {
                affected.Add(messageIndex);
            }
        }

        var entries = new List<ReductionEntry>(affected.Count);
        foreach (var messageIndex in affected)
        {
            var message = messages[messageIndex];
            if (IsCovered(covered, message.Id, CoveredImages))
            {
                continue;
            }

            var tokensBefore = TokenEstimator.EstimateMessage(message);
            var tokensAfter = EstimateAfterDrop(message, dropThinking: false, dropImages: true);
            entries.Add(new ReductionEntry(
                NewId(),
                "images",
                [message.Id],
                null,
                null,
                ["image"],
                tokensBefore,
                tokensAfter,
                NowMs()));
        }

        return entries;
    }

    private (List<ReductionEntry> Entries, List<string?> OverflowContents) PlanCore(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ReductionEntry> existingReductions,
        ShakeMode mode,
        long protectRecentTokens,
        bool auto,
        bool materializeOverflow)
    {
        var count = messages.Count;
        if (count == 0)
        {
            return ([], []);
        }

        var covered = CollectCovered(existingReductions);
        var protectedFlags = ComputeProtectedFlags(messages, protectRecentTokens);
        var usesByCallId = CollectToolUses(messages);

        Dictionary<string, int>? latestReads = null;
        if (mode is ShakeMode.All or ShakeMode.Elide)
        {
            latestReads = CollectLatestReads(messages, usesByCallId);
        }

        var planned = new List<PlannedReduction>();
        var plannedKeys = new HashSet<(string Id, string Category)>();
        var baseOverflowNumber = _overflow.Count;
        var pruneOrdinal = 0;

        bool CanPlan(int index, string category)
        {
            var message = messages[index];
            return !protectedFlags[index]
                && !IsCovered(covered, message.Id, category)
                && !plannedKeys.Contains((message.Id, category))
                && !IsProtectedToolMessage(message, usesByCallId);
        }

        void MarkPlanned(string id, string category) => plannedKeys.Add((id, category));

        void AddToolReplacement(int index, string kind, string replacement)
        {
            var message = messages[index];
            planned.Add(new PlannedReduction
            {
                MessageIndex = index,
                Kind = kind,
                TargetId = message.Id,
                ReplacementText = replacement,
                TokensBefore = TokenEstimator.EstimateMessage(message),
                TokensAfter = EstimateAfterToolReplace(message, replacement),
            });
            MarkPlanned(message.Id, CoveredContent);
        }

        // Phase 1: dead weight (useless results + stale reads).
        if (mode is ShakeMode.All or ShakeMode.Elide)
        {
            for (var i = 0; i < count; i++)
            {
                var message = messages[i];
                if (message.Role != ChatRole.Tool || !CanPlan(i, CoveredContent))
                {
                    continue;
                }

                if (auto && IsAutoSkippedTool(message, usesByCallId))
                {
                    continue;
                }

                if (latestReads is not null
                    && TryGetReadPath(message, usesByCallId, out var path)
                    && latestReads.TryGetValue(path, out var latestIndex)
                    && latestIndex > i)
                {
                    AddToolReplacement(i, "supersede", $"[Older read of {path} superseded]");
                    continue;
                }

                if (IsDeadWeight(message))
                {
                    AddToolReplacement(i, "elide", ElideReplacement);
                }
            }
        }

        // Phase 2: large tool outputs -> overflow store.
        if (mode == ShakeMode.All)
        {
            for (var i = 0; i < count; i++)
            {
                var message = messages[i];
                if (message.Role != ChatRole.Tool || !CanPlan(i, CoveredContent))
                {
                    continue;
                }

                if (auto && IsAutoSkippedTool(message, usesByCallId))
                {
                    continue;
                }

                if (ToolContentTokens(message) <= PruneThresholdTokens)
                {
                    continue;
                }

                var predictedRef = OverflowStore.LocalUriFor(baseOverflowNumber + pruneOrdinal);
                pruneOrdinal++;
                var predictedReplacement = $"[Output stored at {predictedRef} - use read to retrieve]";
                planned.Add(new PlannedReduction
                {
                    MessageIndex = i,
                    Kind = "prune",
                    TargetId = message.Id,
                    PredictedRef = predictedRef,
                    OverflowContent = CollectToolContents(message),
                    TokensBefore = TokenEstimator.EstimateMessage(message),
                    TokensAfter = EstimateAfterToolReplace(message, predictedReplacement),
                });
                MarkPlanned(message.Id, CoveredContent);
            }
        }

        // Phase 2b: oversized fenced code blocks inside tool results (elide / all modes).
        if (mode is ShakeMode.All or ShakeMode.Elide)
        {
            for (var i = 0; i < count; i++)
            {
                var message = messages[i];
                if (message.Role != ChatRole.Tool || !CanPlan(i, CoveredContent))
                {
                    continue;
                }

                if (auto && IsAutoSkippedTool(message, usesByCallId))
                {
                    continue;
                }

                var content = CollectToolContents(message);
                var folded = FoldLargeFences(content);
                if (folded is null)
                {
                    continue;
                }

                AddToolReplacement(i, "fence", folded);
            }
        }

        // Phase 2c: oversized tool-call arguments on assistant messages (elide / all modes).
        if (mode is ShakeMode.All or ShakeMode.Elide)
        {
            for (var i = 0; i < count; i++)
            {
                var message = messages[i];
                if (message.Role != ChatRole.Assistant || !CanPlan(i, CoveredToolArgs))
                {
                    continue;
                }

                if (!HasOversizedToolArgs(message))
                {
                    continue;
                }

                planned.Add(new PlannedReduction
                {
                    MessageIndex = i,
                    Kind = "toolArgs",
                    TargetId = message.Id,
                    DropPartKinds = ["toolArguments"],
                    TokensBefore = TokenEstimator.EstimateMessage(message),
                    TokensAfter = EstimateAfterToolArgsFold(message),
                });
                MarkPlanned(message.Id, CoveredToolArgs);
            }
        }

        // Phase 3: old thinking on completed assistant turns (no tool_use in the message).
        if (mode is ShakeMode.All or ShakeMode.Thinking)
        {
            for (var i = 0; i < count; i++)
            {
                var message = messages[i];
                if (message.Role != ChatRole.Assistant || !CanPlan(i, CoveredThinking))
                {
                    continue;
                }

                if (!HasThinking(message) || HasToolUse(message))
                {
                    continue;
                }

                planned.Add(new PlannedReduction
                {
                    MessageIndex = i,
                    Kind = "thinking",
                    TargetId = message.Id,
                    DropPartKinds = ["thinking"],
                    TokensBefore = TokenEstimator.EstimateMessage(message),
                    TokensAfter = EstimateAfterDrop(message, dropThinking: true, dropImages: false),
                });
                MarkPlanned(message.Id, CoveredThinking);
            }
        }

        // Phase 4 (images-only manual mode): drop images on user/tool messages.
        if (mode == ShakeMode.Images)
        {
            for (var i = 0; i < count; i++)
            {
                var message = messages[i];
                if (message.Role is not (ChatRole.User or ChatRole.Tool) || !CanPlan(i, CoveredImages))
                {
                    continue;
                }

                if (!HasImages(message))
                {
                    continue;
                }

                planned.Add(new PlannedReduction
                {
                    MessageIndex = i,
                    Kind = "images",
                    TargetId = message.Id,
                    DropPartKinds = ["image"],
                    TokensBefore = TokenEstimator.EstimateMessage(message),
                    TokensAfter = EstimateAfterDrop(message, dropThinking: false, dropImages: true),
                });
                MarkPlanned(message.Id, CoveredImages);
            }
        }

        if (planned.Count == 0)
        {
            return ([], []);
        }

        if (auto)
        {
            long totalSavings = 0;
            foreach (var candidate in planned)
            {
                totalSavings += candidate.TokensBefore - candidate.TokensAfter;
            }

            if (totalSavings < AutoMinSavingsTokens)
            {
                return ([], []);
            }

            // Rank old messages by lexical overlap with the latest user message + recency; least
            // relevant / oldest candidates are rewritten first. Manual shake keeps phase order.
            var userTerms = CollectLatestUserTerms(messages);
            planned.Sort((left, right) =>
            {
                var leftScore = RelevanceScore(messages[left.MessageIndex], userTerms, left.MessageIndex, count);
                var rightScore = RelevanceScore(messages[right.MessageIndex], userTerms, right.MessageIndex, count);
                var compare = leftScore.CompareTo(rightScore);
                return compare != 0 ? compare : left.MessageIndex.CompareTo(right.MessageIndex);
            });
        }

        var entries = new List<ReductionEntry>(planned.Count);
        var overflowContents = new List<string?>(planned.Count);
        foreach (var candidate in planned)
        {
            string? replacementText = candidate.ReplacementText;
            string? replacementRef = candidate.ReplacementRef;
            var tokensAfter = candidate.TokensAfter;
            string? pendingOverflow = null;

            if (candidate.OverflowContent is not null)
            {
                if (materializeOverflow)
                {
                    replacementRef = _overflow.Write(candidate.OverflowContent);
                    replacementText = $"[Output stored at {replacementRef} - use read to retrieve]";
                    tokensAfter = EstimateAfterToolReplace(messages[candidate.MessageIndex], replacementText);
                }
                else
                {
                    replacementRef = candidate.PredictedRef ?? OverflowStore.LocalUriFor(baseOverflowNumber);
                    replacementText = $"[Output stored at {replacementRef} - use read to retrieve]";
                    pendingOverflow = candidate.OverflowContent;
                }
            }

            overflowContents.Add(pendingOverflow);
            entries.Add(new ReductionEntry(
                NewId(),
                candidate.Kind,
                [candidate.TargetId],
                replacementText,
                replacementRef,
                candidate.DropPartKinds,
                candidate.TokensBefore,
                tokensAfter,
                NowMs()));
        }

        return (entries, overflowContents);
    }

    private static bool[] ComputeProtectedFlags(IReadOnlyList<ChatMessage> messages, long protectRecentTokens)
    {
        var flags = new bool[messages.Count];
        if (protectRecentTokens <= 0)
        {
            return flags;
        }

        long accumulated = 0;
        for (var i = messages.Count - 1; i >= 0 && accumulated < protectRecentTokens; i--)
        {
            flags[i] = true;
            accumulated += TokenEstimator.EstimateMessage(messages[i]);
        }

        return flags;
    }

    private static Dictionary<string, HashSet<string>> CollectCovered(IReadOnlyList<ReductionEntry> existingReductions)
    {
        var covered = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var reduction in existingReductions)
        {
            if (reduction?.TargetEventIds is not { Count: > 0 } targets)
            {
                continue;
            }

            var categories = CoveredCategories(reduction);
            foreach (var target in targets)
            {
                if (string.IsNullOrEmpty(target))
                {
                    continue;
                }

                if (!covered.TryGetValue(target, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    covered[target] = set;
                }

                foreach (var category in categories)
                {
                    set.Add(category);
                }
            }
        }

        return covered;
    }

    private static HashSet<string> CoveredCategories(ReductionEntry reduction)
    {
        var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (reduction.DropPartKinds is { Count: > 0 } drops)
        {
            foreach (var drop in drops)
            {
                if (string.IsNullOrEmpty(drop))
                {
                    continue;
                }

                if (string.Equals(drop, "thinking", StringComparison.OrdinalIgnoreCase))
                {
                    categories.Add(CoveredThinking);
                }
                else if (string.Equals(drop, "image", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(drop, "images", StringComparison.OrdinalIgnoreCase))
                {
                    categories.Add(CoveredImages);
                }
                else if (string.Equals(drop, "toolArguments", StringComparison.OrdinalIgnoreCase))
                {
                    categories.Add(CoveredToolArgs);
                }
                else
                {
                    categories.Add(CoveredContent);
                }
            }
        }

        if (!string.IsNullOrEmpty(reduction.Kind))
        {
            if (string.Equals(reduction.Kind, "thinking", StringComparison.OrdinalIgnoreCase))
            {
                categories.Add(CoveredThinking);
            }
            else if (string.Equals(reduction.Kind, "images", StringComparison.OrdinalIgnoreCase))
            {
                categories.Add(CoveredImages);
            }
            else if (string.Equals(reduction.Kind, "toolArgs", StringComparison.OrdinalIgnoreCase))
            {
                categories.Add(CoveredToolArgs);
            }
            else
            {
                categories.Add(CoveredContent);
            }
        }
        else if (reduction.ReplacementText is not null || reduction.ReplacementRef is not null)
        {
            categories.Add(CoveredContent);
        }

        return categories;
    }

    private static bool IsCovered(
        Dictionary<string, HashSet<string>> covered,
        string messageId,
        string category) =>
        covered.TryGetValue(messageId, out var set) && set.Contains(category);

    private static Dictionary<string, ToolUsePart>? CollectToolUses(IReadOnlyList<ChatMessage> messages)
    {
        Dictionary<string, ToolUsePart>? uses = null;
        foreach (var message in messages)
        {
            foreach (var part in message.Parts)
            {
                if (part is ToolUsePart use && !string.IsNullOrEmpty(use.CallId))
                {
                    uses ??= new Dictionary<string, ToolUsePart>(StringComparer.Ordinal);
                    uses[use.CallId] = use;
                }
            }
        }

        return uses;
    }

    private static Dictionary<string, int>? CollectLatestReads(
        IReadOnlyList<ChatMessage> messages,
        Dictionary<string, ToolUsePart>? usesByCallId)
    {
        Dictionary<string, int>? latest = null;
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role != ChatRole.Tool)
            {
                continue;
            }

            if (TryGetReadPath(message, usesByCallId, out var path))
            {
                latest ??= new Dictionary<string, int>(StringComparer.Ordinal);
                latest[path] = i;
            }
        }

        return latest;
    }

    private static bool TryGetReadPath(
        ChatMessage message,
        Dictionary<string, ToolUsePart>? usesByCallId,
        out string path)
    {
        path = string.Empty;
        if (usesByCallId is null)
        {
            return false;
        }

        foreach (var part in message.Parts)
        {
            if (part is not ToolResultPart result
                || string.IsNullOrEmpty(result.CallId)
                || !usesByCallId.TryGetValue(result.CallId, out var use))
            {
                continue;
            }

            if (!string.Equals(use.Name, "read", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var candidate = TryGetPathArgument(use.ArgumentsJson);
            if (candidate is not null)
            {
                path = candidate;
                return true;
            }
        }

        return false;
    }

    private static string? TryGetPathArgument(string? argumentsJson) =>
        SessionFormat.TryExtractToolPath(argumentsJson, out var path) ? path : null;

    private static bool IsProtectedToolMessage(ChatMessage message, Dictionary<string, ToolUsePart>? usesByCallId)
    {
        if (message.Role != ChatRole.Tool)
        {
            return false;
        }

        foreach (var part in message.Parts)
        {
            if (part is not ToolResultPart result)
            {
                continue;
            }

            // skill:// resources (read tool output carrying the skill marker) are never folded.
            if ((result.Content ?? string.Empty).TrimStart().StartsWith("<!-- skill:", StringComparison.Ordinal))
            {
                return true;
            }

            if (usesByCallId is null
                || string.IsNullOrEmpty(result.CallId)
                || !usesByCallId.TryGetValue(result.CallId, out var use))
            {
                continue;
            }

            if (IsProtectedToolName(use.Name))
            {
                return true;
            }

            if (string.Equals(use.Name, "read", StringComparison.OrdinalIgnoreCase)
                && TryGetPathArgument(use.ArgumentsJson) is { } path
                && path.StartsWith("skill://", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsProtectedToolName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var trimmed = name.Trim();
        return trimmed.Equals("ask", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("question", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("skill", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAutoSkippedTool(ChatMessage message, Dictionary<string, ToolUsePart>? usesByCallId)
    {
        if (IsProtectedToolMessage(message, usesByCallId))
        {
            return true;
        }

        return ToolContentTokens(message) < AutoMinToolResultTokens;
    }

    private static bool IsDeadWeight(ChatMessage message)
    {
        var hasResult = false;
        foreach (var part in message.Parts)
        {
            if (part is ToolResultPart result)
            {
                hasResult = true;
                if (!IsDeadResult(result))
                {
                    return false;
                }
            }
        }

        return hasResult;
    }

    private static bool IsDeadResult(ToolResultPart result)
    {
        var content = result.Content ?? string.Empty;
        if (string.IsNullOrWhiteSpace(content))
        {
            return true;
        }

        var trimmed = content.Trim();
        if (string.Equals(trimmed, "(no output)", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmed.Length < 20 && !result.IsError;
    }

    private static long ToolContentTokens(ChatMessage message)
    {
        long total = 0;
        foreach (var part in message.Parts)
        {
            if (part is ToolResultPart result)
            {
                total += TokenEstimator.Estimate(result.Content);
            }
        }

        return total;
    }

    private static string CollectToolContents(ChatMessage message)
    {
        var resultCount = 0;
        string? single = null;
        foreach (var part in message.Parts)
        {
            if (part is ToolResultPart result)
            {
                single = result.Content ?? string.Empty;
                resultCount++;
            }
        }

        if (resultCount <= 1)
        {
            return single ?? string.Empty;
        }

        var builder = new System.Text.StringBuilder();
        var first = true;
        foreach (var part in message.Parts)
        {
            if (part is not ToolResultPart result)
            {
                continue;
            }

            if (!first)
            {
                builder.Append("\n\n");
            }

            builder.Append(result.Content ?? string.Empty);
            first = false;
        }

        return builder.ToString();
    }
    private static bool HasThinking(ChatMessage message)
    {
        foreach (var part in message.Parts)
        {
            if (part is ThinkingPart)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasToolUse(ChatMessage message)
    {
        foreach (var part in message.Parts)
        {
            if (part is ToolUsePart)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasImages(ChatMessage message)
    {
        foreach (var part in message.Parts)
        {
            if (part is ImagePart)
            {
                return true;
            }

            if (part is ToolResultPart { Images: { Count: > 0 } })
            {
                return true;
            }
        }

        return false;
    }

    private static long EstimateAfterToolReplace(ChatMessage message, string replacement)
    {
        long total = 4;
        foreach (var part in message.Parts)
        {
            if (part is ToolResultPart)
            {
                // Replayer replaces the content and clears images; other parts stay untouched.
                total += TokenEstimator.Estimate(replacement) + 8;
            }
            else
            {
                total += TokenEstimator.EstimatePart(part);
            }
        }

        return total;
    }

    private static long EstimateAfterDrop(ChatMessage message, bool dropThinking, bool dropImages)
    {
        long total = 4;
        foreach (var part in message.Parts)
        {
            if (part is ThinkingPart && dropThinking)
            {
                continue;
            }

            if (part is ImagePart && dropImages)
            {
                continue;
            }

            if (part is ToolResultPart result && dropImages)
            {
                total += TokenEstimator.Estimate(result.Content) + 8;
                continue;
            }

            total += TokenEstimator.EstimatePart(part);
        }

        return total;
    }

    private static bool HasOversizedToolArgs(ChatMessage message)
    {
        foreach (var part in message.Parts)
        {
            if (part is ToolUsePart use
                && Encoding.UTF8.GetByteCount(use.ArgumentsJson ?? string.Empty) > ToolArgsElideThresholdBytes)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Builds the valid JSON placeholder replacing oversized tool-call arguments.</summary>
    public static string FormatOmittedToolArgs(int bytes) =>
        $"{{\"_omittedBytes\":{bytes.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}";

    /// <summary>Folds fenced code blocks larger than <see cref="FenceElideThresholdBytes"/> to head+marker+tail.</summary>
    public static string? FoldLargeFences(string content)
    {
        if (string.IsNullOrEmpty(content) || content.IndexOf("```", StringComparison.Ordinal) < 0)
        {
            return null;
        }

        StringBuilder? builder = null;
        var copiedUntil = 0;
        var position = 0;
        while (position < content.Length)
        {
            var lineStart = position;
            var lineEnd = content.IndexOf('\n', position);
            var next = lineEnd < 0 ? content.Length : lineEnd + 1;
            var line = lineEnd < 0 ? content[lineStart..] : content[lineStart..lineEnd];
            var trimmed = line.TrimStart();
            if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                position = next;
                continue;
            }

            // Opening fence: find the closing fence line (a line starting with ``` after the opener).
            var blockEnd = -1;
            var scan = next;
            while (scan < content.Length)
            {
                var closeEnd = content.IndexOf('\n', scan);
                var closeNext = closeEnd < 0 ? content.Length : closeEnd + 1;
                var closeLine = closeEnd < 0 ? content[scan..] : content[scan..closeEnd];
                if (closeLine.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    blockEnd = closeNext;
                    break;
                }

                scan = closeNext;
            }

            if (blockEnd < 0)
            {
                break;
            }

            var block = content[lineStart..blockEnd];
            var blockBytes = Encoding.UTF8.GetByteCount(block);
            if (blockBytes > FenceElideThresholdBytes)
            {
                var head = Utf8Prefix(block, FenceKeepBytes, out var headBytes);
                var tail = Utf8Suffix(block, FenceKeepBytes, out var tailBytes);
                var elided = blockBytes - headBytes - tailBytes;
                builder ??= new StringBuilder(content.Length);
                builder.Append(content, copiedUntil, lineStart - copiedUntil);
                builder.Append(head);
                builder.Append("[… ").Append(elided).Append(" bytes elided …]");
                builder.Append(tail);
                copiedUntil = blockEnd;
            }

            position = blockEnd;
        }

        if (builder is null)
        {
            return null;
        }

        builder.Append(content, copiedUntil, content.Length - copiedUntil);
        return builder.ToString();
    }

    private static string Utf8Prefix(string text, int maxBytes, out int consumedBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            consumedBytes = Encoding.UTF8.GetByteCount(text);
            return text;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        var end = maxBytes;
        while (end > 0 && end < bytes.Length && (bytes[end] & 0xC0) == 0x80)
        {
            end--;
        }

        consumedBytes = end;
        return Encoding.UTF8.GetString(bytes, 0, end);
    }

    private static string Utf8Suffix(string text, int maxBytes, out int consumedBytes)
    {
        var all = Encoding.UTF8.GetBytes(text);
        if (all.Length <= maxBytes)
        {
            consumedBytes = all.Length;
            return text;
        }

        var start = all.Length - maxBytes;
        while (start < all.Length && (all[start] & 0xC0) == 0x80)
        {
            start++;
        }

        consumedBytes = all.Length - start;
        return Encoding.UTF8.GetString(all, start, all.Length - start);
    }

    private static long EstimateAfterToolArgsFold(ChatMessage message)
    {
        long total = 4;
        foreach (var part in message.Parts)
        {
            if (part is ToolUsePart use)
            {
                var bytes = Encoding.UTF8.GetByteCount(use.ArgumentsJson ?? string.Empty);
                var args = bytes > ToolArgsElideThresholdBytes ? FormatOmittedToolArgs(bytes) : use.ArgumentsJson;
                total += TokenEstimator.Estimate(args) + TokenEstimator.Estimate(use.Name) + 8;
            }
            else
            {
                total += TokenEstimator.EstimatePart(part);
            }
        }

        return total;
    }

    private static HashSet<string>? CollectLatestUserTerms(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == ChatRole.User)
            {
                var terms = ExtractTerms(messages[i]);
                return terms.Count == 0 ? null : terms;
            }
        }

        return null;
    }

    private static HashSet<string> ExtractTerms(ChatMessage message)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in message.Parts)
        {
            if (part is TextPart text)
            {
                AddTerms(terms, text.Text);
            }
        }

        return terms;
    }

    private static void AddTerms(HashSet<string> terms, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isWord = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (isWord)
            {
                if (start < 0)
                {
                    start = i;
                }
            }
            else if (start >= 0)
            {
                if (i - start >= 2)
                {
                    terms.Add(text[start..i].ToLowerInvariant());
                }

                start = -1;
            }
        }
    }

    private static double RelevanceScore(
        ChatMessage message,
        HashSet<string>? userTerms,
        int index,
        int count)
    {
        double recency = count <= 1 ? 1.0 : index / (double)(count - 1);
        if (userTerms is null || userTerms.Count == 0)
        {
            return recency;
        }

        var messageTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in message.Parts)
        {
            switch (part)
            {
                case TextPart text:
                    AddTerms(messageTerms, text.Text);
                    break;
                case ToolResultPart result:
                    AddTerms(messageTerms, result.Content);
                    break;
                case ToolUsePart use:
                    AddTerms(messageTerms, use.ArgumentsJson);
                    break;
            }
        }

        var overlap = 0;
        foreach (var term in messageTerms)
        {
            if (userTerms.Contains(term))
            {
                overlap++;
            }
        }

        return overlap * 2.0 + recency;
    }

    private static string NewId() => "red-" + Guid.NewGuid().ToString("N")[..8];

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private sealed class PlannedReduction
    {
        public int MessageIndex { get; init; }
        public string Kind { get; init; } = string.Empty;
        public string TargetId { get; init; } = string.Empty;
        public string? ReplacementText { get; init; }
        public string? ReplacementRef { get; init; }
        public string? PredictedRef { get; init; }
        public string? OverflowContent { get; init; }
        public IReadOnlyList<string>? DropPartKinds { get; init; }
        public long TokensBefore { get; init; }
        public long TokensAfter { get; init; }
    }
}
