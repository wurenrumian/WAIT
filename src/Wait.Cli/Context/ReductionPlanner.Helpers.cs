using System.Buffers;
using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;
using Wait.Cli.Session;

namespace Wait.Cli.Context;

public sealed partial class ReductionPlanner
{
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
        var partialImageOnly = false;
        var hasWholeImageDrop = false;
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
                    hasWholeImageDrop = true;
                }
                else if (drop.StartsWith(ReductionPlanner.ImageDropIndexPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    // Per-attachment eviction: remaining images are still planned/evictable.
                    partialImageOnly = true;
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
                if (!partialImageOnly || hasWholeImageDrop)
                {
                    categories.Add(CoveredImages);
                }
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
        Dictionary<string, ToolUsePart>? usesByCallId,
        Dictionary<string, string?>? pathByCallId)
    {
        Dictionary<string, int>? latest = null;
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role != ChatRole.Tool)
            {
                continue;
            }

            if (TryGetReadPath(message, usesByCallId, pathByCallId, out var path))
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
        Dictionary<string, string?>? pathByCallId,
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

            var candidate = GetToolPath(use, pathByCallId);
            if (candidate is not null)
            {
                path = candidate;
                return true;
            }
        }

        return false;
    }

    private static string? GetToolPath(ToolUsePart use, Dictionary<string, string?>? pathByCallId)
    {
        if (pathByCallId is null)
        {
            return TryGetPathArgument(use.ArgumentsJson);
        }

        if (!string.IsNullOrEmpty(use.CallId) && pathByCallId.TryGetValue(use.CallId, out var cached))
        {
            return cached;
        }

        var path = TryGetPathArgument(use.ArgumentsJson);
        if (!string.IsNullOrEmpty(use.CallId))
        {
            pathByCallId[use.CallId] = path;
        }

        return path;
    }

    private static string? TryGetPathArgument(string? argumentsJson) =>
        SessionFormat.TryExtractToolPath(argumentsJson, out var path) ? path : null;

    private static bool IsProtectedToolMessage(
        ChatMessage message,
        Dictionary<string, ToolUsePart>? usesByCallId,
        Dictionary<string, string?>? pathByCallId)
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
                && GetToolPath(use, pathByCallId) is { } path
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

    private static bool IsAutoSkippedTool(
        ChatMessage message,
        Dictionary<string, ToolUsePart>? usesByCallId,
        Dictionary<string, string?>? pathByCallId)
    {
        if (IsProtectedToolMessage(message, usesByCallId, pathByCallId))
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
            var lineLength = lineEnd < 0 ? content.Length - lineStart : lineEnd - lineStart;
            if (!StartsWithFence(content.AsSpan(lineStart, lineLength)))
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
                var closeLength = closeEnd < 0 ? content.Length - scan : closeEnd - scan;
                if (StartsWithFence(content.AsSpan(scan, closeLength)))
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

            var blockBytes = Encoding.UTF8.GetByteCount(content.AsSpan(lineStart, blockEnd - lineStart));
            if (blockBytes > FenceElideThresholdBytes)
            {
                var rented = ArrayPool<byte>.Shared.Rent(blockBytes);
                try
                {
                    Encoding.UTF8.GetBytes(content.AsSpan(lineStart, blockEnd - lineStart), rented);
                    var headEnd = FenceKeepBytes;
                    while (headEnd > 0 && headEnd < blockBytes && (rented[headEnd] & 0xC0) == 0x80)
                    {
                        headEnd--;
                    }

                    var tailStart = blockBytes - FenceKeepBytes;
                    if (tailStart < 0)
                    {
                        tailStart = 0;
                    }

                    while (tailStart < blockBytes && (rented[tailStart] & 0xC0) == 0x80)
                    {
                        tailStart++;
                    }

                    var elided = blockBytes - headEnd - (blockBytes - tailStart);
                    builder ??= new StringBuilder(content.Length);
                    builder.Append(content, copiedUntil, lineStart - copiedUntil);
                    builder.Append(Encoding.UTF8.GetString(rented, 0, headEnd));
                    builder.Append("[… ").Append(elided).Append(" bytes elided …]");
                    builder.Append(Encoding.UTF8.GetString(rented, tailStart, blockBytes - tailStart));
                    copiedUntil = blockEnd;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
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

    private static bool StartsWithFence(ReadOnlySpan<char> line) =>
        line.TrimStart().StartsWith("```".AsSpan(), StringComparison.Ordinal);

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
                    terms.Add(text[start..i]);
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
}
