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
/// Layer-3/4 reduction planner. Pure planning: raw messages are never modified; each planned
/// <see cref="ReductionEntry"/> targets one message and is appended to the session log.
/// </summary>
public sealed class ReductionPlanner
{
    private const long AutoProtectRecentTokens = 40000;
    private const long AutoMinSavingsTokens = 20000;
    private const long PruneThresholdTokens = 2000;
    private const long AutoMinToolResultTokens = 50;
    private const string ElideReplacement = "[Uneventful result elided]";

    private static readonly string[] PathKeys = ["path", "filePath", "file_path", "file"];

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

        return Plan(messages, existingReductions, mode, Math.Max(0, protectRecentTokens), auto: false);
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

        return Plan(messages, existingReductions, ShakeMode.All, AutoProtectRecentTokens, auto: true);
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
            if (covered.Contains(message.Id))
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

    private List<ReductionEntry> Plan(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ReductionEntry> existingReductions,
        ShakeMode mode,
        long protectRecentTokens,
        bool auto)
    {
        var count = messages.Count;
        if (count == 0)
        {
            return [];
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
        var plannedIds = new HashSet<string>(StringComparer.Ordinal);
        var baseOverflowNumber = _overflow.Count;
        var pruneOrdinal = 0;

        bool CanPlan(int index)
        {
            var message = messages[index];
            return !protectedFlags[index]
                && !covered.Contains(message.Id)
                && !plannedIds.Contains(message.Id)
                && !IsProtectedToolMessage(message, usesByCallId);
        }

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
            plannedIds.Add(message.Id);
        }

        // Phase 1: dead weight (useless results + stale reads).
        if (mode is ShakeMode.All or ShakeMode.Elide)
        {
            for (var i = 0; i < count; i++)
            {
                var message = messages[i];
                if (message.Role != ChatRole.Tool || !CanPlan(i))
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
                if (message.Role != ChatRole.Tool || !CanPlan(i))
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
                    OverflowContent = CollectToolContents(message),
                    TokensBefore = TokenEstimator.EstimateMessage(message),
                    TokensAfter = EstimateAfterToolReplace(message, predictedReplacement),
                });
                plannedIds.Add(message.Id);
            }
        }

        // Phase 3: old thinking on completed assistant turns (no tool_use in the message).
        if (mode is ShakeMode.All or ShakeMode.Thinking)
        {
            for (var i = 0; i < count; i++)
            {
                var message = messages[i];
                if (message.Role != ChatRole.Assistant || !CanPlan(i))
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
                plannedIds.Add(message.Id);
            }
        }

        // Phase 4 (images-only manual mode): drop images on user/tool messages.
        if (mode == ShakeMode.Images)
        {
            for (var i = 0; i < count; i++)
            {
                var message = messages[i];
                if (message.Role is not (ChatRole.User or ChatRole.Tool) || !CanPlan(i))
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
                plannedIds.Add(message.Id);
            }
        }

        if (planned.Count == 0)
        {
            return [];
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
                return [];
            }
        }

        var entries = new List<ReductionEntry>(planned.Count);
        foreach (var candidate in planned)
        {
            string? replacementText = candidate.ReplacementText;
            string? replacementRef = candidate.ReplacementRef;
            var tokensAfter = candidate.TokensAfter;

            if (candidate.OverflowContent is not null)
            {
                replacementRef = _overflow.Write(candidate.OverflowContent);
                replacementText = $"[Output stored at {replacementRef} - use read to retrieve]";
                tokensAfter = EstimateAfterToolReplace(messages[candidate.MessageIndex], replacementText);
            }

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

        return entries;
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

    private static HashSet<string> CollectCovered(IReadOnlyList<ReductionEntry> existingReductions)
    {
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reduction in existingReductions)
        {
            if (reduction?.TargetEventIds is not { Count: > 0 } targets)
            {
                continue;
            }

            foreach (var target in targets)
            {
                if (!string.IsNullOrEmpty(target))
                {
                    covered.Add(target);
                }
            }
        }

        return covered;
    }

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

    private static string? TryGetPathArgument(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var key in PathKeys)
            {
                if (document.RootElement.TryGetProperty(key, out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    var path = value.GetString();
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        return path;
                    }
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsProtectedToolMessage(ChatMessage message, Dictionary<string, ToolUsePart>? usesByCallId)
    {
        if (message.Role != ChatRole.Tool || usesByCallId is null)
        {
            return false;
        }

        foreach (var part in message.Parts)
        {
            if (part is ToolResultPart result
                && !string.IsNullOrEmpty(result.CallId)
                && usesByCallId.TryGetValue(result.CallId, out var use)
                && IsProtectedToolName(use.Name))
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

    private static string NewId() => "red-" + Guid.NewGuid().ToString("N")[..8];

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private sealed class PlannedReduction
    {
        public int MessageIndex { get; init; }
        public string Kind { get; init; } = string.Empty;
        public string TargetId { get; init; } = string.Empty;
        public string? ReplacementText { get; init; }
        public string? ReplacementRef { get; init; }
        public string? OverflowContent { get; init; }
        public IReadOnlyList<string>? DropPartKinds { get; init; }
        public long TokensBefore { get; init; }
        public long TokensAfter { get; init; }
    }
}
