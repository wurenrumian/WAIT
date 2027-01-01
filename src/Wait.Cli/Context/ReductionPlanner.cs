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
public sealed partial class ReductionPlanner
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
    private readonly long _autoProtectRecentTokens;
    private readonly long _autoMinSavingsTokens;

    public ReductionPlanner(WaitConfig config, OverflowStore overflow)
    {
        ArgumentNullException.ThrowIfNull(overflow);
        _overflow = overflow;
        _evictionStep = config?.Images?.EvictionStep ?? 0.25;
        var reduction = config?.Context?.Reduction;
        _autoProtectRecentTokens = Math.Max(0, reduction?.ProtectRecentTokens ?? AutoProtectRecentTokens);
        _autoMinSavingsTokens = Math.Max(0, reduction?.MinSavingTokens ?? AutoMinSavingsTokens);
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
            _autoProtectRecentTokens,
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
            _autoProtectRecentTokens,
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
        var pathByCallId = usesByCallId is null ? null : new Dictionary<string, string?>(StringComparer.Ordinal);

        Dictionary<string, int>? latestReads = null;
        if (mode is ShakeMode.All or ShakeMode.Elide)
        {
            latestReads = CollectLatestReads(messages, usesByCallId, pathByCallId);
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
                && !IsProtectedToolMessage(message, usesByCallId, pathByCallId);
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

                if (auto && IsAutoSkippedTool(message, usesByCallId, pathByCallId))
                {
                    continue;
                }

                if (latestReads is not null
                    && TryGetReadPath(message, usesByCallId, pathByCallId, out var path)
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

                if (auto && IsAutoSkippedTool(message, usesByCallId, pathByCallId))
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

                if (auto && IsAutoSkippedTool(message, usesByCallId, pathByCallId))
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

            if (totalSavings < _autoMinSavingsTokens)
            {
                return ([], []);
            }

            // Rank old messages by lexical overlap with the latest user message + recency; least
            // relevant / oldest candidates are rewritten first. Manual shake keeps phase order.
            var userTerms = CollectLatestUserTerms(messages);
            foreach (var candidate in planned)
            {
                candidate.Score = RelevanceScore(messages[candidate.MessageIndex], userTerms, candidate.MessageIndex, count);
            }

            planned.Sort(static (left, right) =>
            {
                var compare = left.Score.CompareTo(right.Score);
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
        public double Score { get; set; }
    }
}
