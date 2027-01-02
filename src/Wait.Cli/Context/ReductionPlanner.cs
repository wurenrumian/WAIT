using System.Globalization;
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
/// Layer-3/4 reduction planner. Raw messages are never modified; each planned
/// <see cref="ReductionEntry"/> targets one message and is appended to the session log.
/// </summary>
public sealed partial class ReductionPlanner
{
    private const decimal ColdResumeMinShare = 0.40m;
    private const long PruneThresholdTokens = 2000;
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

    public ReductionPlanner(WaitConfig config, OverflowStore overflow)
    {
        ArgumentNullException.ThrowIfNull(overflow);
        _overflow = overflow;
        _evictionStep = config?.Images?.EvictionStep ?? 0.25;
        var reduction = config?.Context?.Reduction;
        _autoProtectRecentTokens = Math.Max(0, reduction?.ProtectRecentTokens ?? ReductionConfig.DefaultProtectRecentTokens);
    }

    /// <summary>Manual <c>/shake</c> plan: respects recent-token protection.</summary>
    public IReadOnlyList<ReductionEntry> PlanShake(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ReductionEntry> existingReductions,
        ShakeMode mode,
        long protectRecentTokens = 20000)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(existingReductions);

        return PlanCore(messages, existingReductions, mode, Math.Max(0, protectRecentTokens), minimumSavings: 0);
    }

    /// <summary>Only cold-resume tool text is eligible. Count net savings before writing any spill files.</summary>
    public IReadOnlyList<ReductionEntry> PlanColdResume(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ReductionEntry> existingReductions,
        long currentTokens)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(existingReductions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(currentTokens);
        var minimumSavings = (long)Math.Ceiling(currentTokens * ColdResumeMinShare);
        return PlanCore(messages, existingReductions, null, _autoProtectRecentTokens, minimumSavings);
    }

    /// <summary>
    /// L2 image over-cap eviction, one attachment at a time. Attachment locators are the original
    /// message id plus the original attachment index (0-based among that message's images), so
    /// duplicates of the same blob are distinct and earlier partial reductions never renumber
    /// later ones. Existing whole-message image reductions are skipped.
    /// </summary>
    public IReadOnlyList<ReductionEntry> PlanImageEviction(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ReductionEntry> existingReductions,
        int maxImages,
        IReadOnlyList<ChatMessage>? rawMessages = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(existingReductions);

        Dictionary<string, ChatMessage>? rawById = null;
        if (rawMessages is not null)
        {
            rawById = new Dictionary<string, ChatMessage>(rawMessages.Count, StringComparer.Ordinal);
            foreach (var raw in rawMessages)
            {
                if (raw is not null)
                {
                    rawById[raw.Id] = raw;
                }
            }
        }

        var owners = new List<(int MessageIndex, string MessageId, int AttachmentIndex)>();
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (HasFullImageCover(existingReductions, message.Id))
            {
                // Legacy/whole-message image reduction already removed every attachment here.
                continue;
            }

            var viewAttachmentCount = CountImageAttachments(message);
            if (viewAttachmentCount == 0)
            {
                continue;
            }

            var original = rawById is not null && rawById.TryGetValue(message.Id, out var raw) ? raw : message;
            var originalCount = Math.Max(viewAttachmentCount, CountImageAttachments(original));
            var dropped = CollectDroppedImageIndexes(existingReductions, message.Id);
            var available = new List<int>(originalCount);
            for (var index = 0; index < originalCount; index++)
            {
                if (!dropped.Contains(index))
                {
                    available.Add(index);
                }
            }

            for (var k = 0; k < viewAttachmentCount; k++)
            {
                var originalIndex = k < available.Count ? available[k] : k;
                owners.Add((i, message.Id, originalIndex));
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

        // Oldest attachments first; group evicted indexes per message preserving order.
        var affected = new List<int>();
        var evictedByMessage = new Dictionary<int, HashSet<int>>();
        for (var i = 0; i < evictCount; i++)
        {
            var owner = owners[i];
            if (!evictedByMessage.TryGetValue(owner.MessageIndex, out var indexes))
            {
                indexes = [];
                evictedByMessage[owner.MessageIndex] = indexes;
                affected.Add(owner.MessageIndex);
            }

            indexes.Add(owner.AttachmentIndex);
        }

        var entries = new List<ReductionEntry>(affected.Count);
        foreach (var messageIndex in affected)
        {
            var message = messages[messageIndex];
            var evicted = evictedByMessage[messageIndex];
            var dropKinds = evicted.Order().Select(index => "image:" + index.ToString(CultureInfo.InvariantCulture)).ToList();
            var tokensBefore = TokenEstimator.EstimateMessage(message);

            // Map original attachment indexes to current view positions for an accurate token delta.
            var viewPositions = new HashSet<int>();
            var original = rawById is not null && rawById.TryGetValue(message.Id, out var raw) ? raw : message;
            var dropped = CollectDroppedImageIndexes(existingReductions, message.Id);
            var originalCount = Math.Max(CountImageAttachments(message), CountImageAttachments(original));
            var viewPosition = 0;
            for (var originalIndex = 0; originalIndex < originalCount; originalIndex++)
            {
                if (dropped.Contains(originalIndex))
                {
                    continue;
                }

                if (evicted.Contains(originalIndex))
                {
                    viewPositions.Add(viewPosition);
                }

                viewPosition++;
            }

            var after = RemoveViewImageAttachments(message, viewPositions);
            var tokensAfter = TokenEstimator.EstimateMessage(after);
            entries.Add(new ReductionEntry(
                NewId(),
                "images",
                [message.Id],
                null,
                null,
                dropKinds,
                tokensBefore,
                tokensAfter,
                NowMs()));
        }

        return entries;
    }

    internal const string ImageDropIndexPrefix = "image:";

    private static bool HasFullImageCover(IReadOnlyList<ReductionEntry> reductions, string messageId)
    {
        foreach (var reduction in reductions)
        {
            if (reduction.TargetEventIds is not { Count: > 0 } targets || !targets.Contains(messageId, StringComparer.Ordinal))
            {
                continue;
            }

            if (reduction.DropPartKinds is { Count: > 0 } drops)
            {
                foreach (var drop in drops)
                {
                    if (string.Equals(drop, "image", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(drop, "images", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                var hasIndexedDrop = drops.Any(static drop =>
                    drop.StartsWith(ImageDropIndexPrefix, StringComparison.OrdinalIgnoreCase));
                if (!hasIndexedDrop &&
                    string.Equals(reduction.Kind, "images", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.Equals(reduction.Kind, "images", StringComparison.OrdinalIgnoreCase))
            {
                // Legacy whole-message images reduction with no explicit drop kinds.
                return true;
            }
        }

        return false;
    }

    private static HashSet<int> CollectDroppedImageIndexes(IReadOnlyList<ReductionEntry> reductions, string messageId)
    {
        var result = new HashSet<int>();
        foreach (var reduction in reductions)
        {
            if (reduction.TargetEventIds is not { Count: > 0 } targets ||
                !targets.Contains(messageId, StringComparer.Ordinal) ||
                reduction.DropPartKinds is not { Count: > 0 } drops)
            {
                continue;
            }

            foreach (var drop in drops)
            {
                if (drop.StartsWith(ImageDropIndexPrefix, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(
                        drop.AsSpan(ImageDropIndexPrefix.Length),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var index))
                {
                    result.Add(index);
                }
            }
        }

        return result;
    }

    private static int CountImageAttachments(ChatMessage message)
    {
        var count = 0;
        foreach (var part in message.Parts)
        {
            if (part is ImagePart)
            {
                count++;
            }
            else if (part is ToolResultPart { Images: { Count: > 0 } images })
            {
                count += images.Count;
            }
        }

        return count;
    }

    private static ChatMessage RemoveViewImageAttachments(ChatMessage message, HashSet<int> positions)
    {
        if (positions.Count == 0)
        {
            return message;
        }

        var parts = new List<ContentPart>(message.Parts.Count);
        var attachment = 0;
        foreach (var part in message.Parts)
        {
            if (part is ImagePart)
            {
                if (!positions.Contains(attachment))
                {
                    parts.Add(part);
                }

                attachment++;
            }
            else if (part is ToolResultPart { Images: { Count: > 0 } images } result)
            {
                List<ImagePart>? remaining = null;
                for (var i = 0; i < images.Count; i++)
                {
                    if (positions.Contains(attachment + i))
                    {
                        if (remaining is null)
                        {
                            remaining = new List<ImagePart>(images.Count - 1);
                            for (var k = 0; k < i; k++)
                            {
                                remaining.Add(images[k]);
                            }
                        }
                    }
                    else
                    {
                        remaining?.Add(images[i]);
                    }
                }

                attachment += images.Count;
                if (remaining is null)
                {
                    parts.Add(part);
                }
                else if (remaining.Count == 0)
                {
                    parts.Add(new ToolResultPart(result.CallId, result.Content, result.IsError, Images: null));
                }
                else
                {
                    parts.Add(new ToolResultPart(result.CallId, result.Content, result.IsError, remaining));
                }
            }
            else
            {
                parts.Add(part);
            }
        }

        return new ChatMessage(message.Id, message.Role, parts);
    }

    private List<ReductionEntry> PlanCore(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ReductionEntry> existingReductions,
        ShakeMode? mode,
        long protectRecentTokens,
        long minimumSavings)
    {
        var count = messages.Count;
        if (count == 0)
        {
            return [];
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
        if (mode is null or ShakeMode.All)
        {
            for (var i = 0; i < count; i++)
            {
                var message = messages[i];
                if (message.Role != ChatRole.Tool || !CanPlan(i, CoveredContent))
                {
                    continue;
                }

                // A text replacement also removes attached images. Leave mixed results intact on resume.
                if ((mode is null && HasImages(message)) || ToolContentTokens(message) <= PruneThresholdTokens)
                {
                    continue;
                }

                var predictedRef = OverflowStore.LocalUriFor(baseOverflowNumber + pruneOrdinal);
                pruneOrdinal++;
                var predictedReplacement = $"[Output stored at {predictedRef} - use read to retrieve]";
                planned.Add(new PlannedReduction
                {
                    Kind = "prune",
                    TargetId = message.Id,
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
            return [];
        }

        if (minimumSavings > 0)
        {
            long totalSavings = 0;
            foreach (var candidate in planned)
            {
                totalSavings += candidate.TokensBefore - candidate.TokensAfter;
            }

            if (totalSavings < minimumSavings)
            {
                return [];
            }
        }

        var entries = new List<ReductionEntry>(planned.Count);
        foreach (var candidate in planned)
        {
            var replacementText = candidate.ReplacementText;
            string? replacementRef = null;
            if (candidate.OverflowContent is not null)
            {
                replacementRef = _overflow.Write(candidate.OverflowContent);
                replacementText = $"[Output stored at {replacementRef} - use read to retrieve]";
            }

            entries.Add(new ReductionEntry(
                NewId(),
                candidate.Kind,
                [candidate.TargetId],
                replacementText,
                replacementRef,
                candidate.DropPartKinds,
                candidate.TokensBefore,
                candidate.TokensAfter,
                NowMs()));
        }

        return entries;
    }

    private sealed class PlannedReduction
    {
        public string Kind { get; init; } = string.Empty;
        public string TargetId { get; init; } = string.Empty;
        public string? ReplacementText { get; init; }
        public string? OverflowContent { get; init; }
        public IReadOnlyList<string>? DropPartKinds { get; init; }
        public long TokensBefore { get; init; }
        public long TokensAfter { get; init; }
    }
}
