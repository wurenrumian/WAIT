using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Providers;

namespace Wait.Cli.Context;

/// <summary>Computed summary-call budgets for one context window.</summary>
public sealed record SummaryBudget(
    long WindowTokens,
    long ReserveTokens,
    long SummaryMaxTokens,
    long InputBudgetTokens);

/// <summary>Serialization knobs for <see cref="SummaryBuilder.SerializeForSummary"/>.</summary>
public sealed record SummarySerializeOptions
{
    /// <summary>Include thinking parts in the transcript passed to the summarizer (default false).</summary>
    public bool IncludeThinking { get; init; }

    /// <summary>Maximum characters of a tool result kept in the summary transcript.</summary>
    public int ToolResultMaxChars { get; init; } = 2000;

    /// <summary>Share of the truncated tool-result body kept from the head (rest from the tail).</summary>
    public double ToolResultHeadRatio { get; init; } = 0.6;

    /// <summary>Maximum characters of a single tool-call argument string value.</summary>
    public int ToolCallValueMaxChars { get; init; } = 500;
}

/// <summary>One serialized summary window bounded by a token budget.</summary>
public sealed record SummaryWindow(
    string Text,
    int MessageCount,
    bool Truncated,
    int ElidedMessages = 0);

/// <summary>One file touched by a summarized tool call.</summary>
public sealed record FileOp(string Path, bool Read, bool Write);

/// <summary>
/// Pure summary-building logic: transcript serialization, token-budgeted windowing, prompt
/// composition and the trailing <c>&lt;files&gt;</c> section. No model or store access.
/// </summary>
public static class SummaryBuilder
{
    public const string ConversationOpen = "<conversation>";
    public const string ConversationClose = "</conversation>";
    public const string PreviousSummaryOpen = "<previous-summary>";
    public const string PreviousSummaryClose = "</previous-summary>";
    public const string TruncatedMarker = "[truncated]";
    public const string MainInstruction =
        "You are summarizing an earlier part of a conversation so it can be replaced by this summary. Capture goals, decisions, constraints, file paths, commands, tool results and open issues that matter for continuing the work. Be dense and factual, no preamble.";
    public const string SplitTurnInstruction =
        "You are summarizing an earlier part of a conversation so it can be replaced by this summary. Summarize the earlier part of the current turn, before the retained tail, so it can be replaced by this summary. Capture goals, decisions, constraints, file paths, commands, tool results and open issues that matter for continuing the work. Be dense and factual, no preamble.";
    public const int DefaultContextWindow = 200_000;
    public const int MaxSummaryTokens = 16384;
    public const int MaxSummaryWindows = 8;
    public const int MaxFiles = 20;

    /// <summary>
    /// reserve = max(floor(reservePercent% * window), reserveMinTokens);
    /// summaryMaxTokens = min(floor(0.8 * reserve), 16384);
    /// inputBudget = floor(window * 0.8) - summaryMaxTokens.
    /// </summary>
    public static SummaryBudget ComputeBudget(CompactionConfig? config, long contextWindow)
    {
        var window = contextWindow > 0 ? contextWindow : DefaultContextWindow;
        var reservePercent = config?.ReservePercent ?? 15;
        if (reservePercent <= 0)
        {
            reservePercent = 15;
        }

        var reserveMin = Math.Max(0, config?.ReserveMinTokens ?? 16384);
        var reserve = Math.Max(reserveMin, (long)Math.Floor(window * reservePercent / 100.0));
        var summaryMax = Math.Min((long)Math.Floor(0.8 * reserve), MaxSummaryTokens);
        if (summaryMax < 1)
        {
            summaryMax = 1;
        }

        var inputBudget = (long)Math.Floor(window * 0.8) - summaryMax;
        if (inputBudget < 1)
        {
            inputBudget = 1;
        }

        return new SummaryBudget(window, reserve, summaryMax, inputBudget);
    }

    /// <summary>Minimum window budget used by overflow-retry halving: max(1024, floor(window / 8)).</summary>
    public static long MinimumWindowBudget(SummaryBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        return Math.Max(1024L, budget.WindowTokens / 8);
    }

    /// <summary>Tokens charged for carrying a previous summary in the next window's prompt.</summary>
    public static long EstimateCarriedTokens(string? previousSummary)
    {
        if (string.IsNullOrWhiteSpace(previousSummary))
        {
            return 0;
        }

        return TokenEstimator.Estimate(previousSummary)
            + TokenEstimator.Estimate(PreviousSummaryOpen + "\n" + PreviousSummaryClose + "\n");
    }

    /// <summary>
    /// Serializes messages to plain text wrapped in <c>&lt;conversation&gt;</c>. Each message has a
    /// role prefix; thinking parts are dropped by default (configurable); tool-call argument string
    /// values are truncated; tool results are head/tail truncated to 2000 chars (ratio 0.6).
    /// </summary>
    public static string SerializeForSummary(
        IReadOnlyList<ChatMessage> messages,
        SummarySerializeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        options ??= new SummarySerializeOptions();

        var sb = new StringBuilder();
        sb.Append(ConversationOpen).Append('\n');
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message is null)
            {
                continue;
            }

            sb.Append(SerializeMessage(message, options)).Append('\n');
        }

        sb.Append(ConversationClose);
        return sb.ToString();
    }

    /// <summary>Serializes a single message block including its role prefix (no trailing newline).</summary>
    public static string SerializeMessage(ChatMessage message, SummarySerializeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        options ??= new SummarySerializeOptions();

        var sb = new StringBuilder();
        sb.Append('[').Append(RoleLabel(message.Role)).Append("]\n");
        foreach (var part in message.Parts)
        {
            switch (part)
            {
                case TextPart text:
                    if (!string.IsNullOrEmpty(text.Text))
                    {
                        sb.Append(text.Text).Append('\n');
                    }

                    break;
                case ThinkingPart thinking:
                    if (options.IncludeThinking && !string.IsNullOrEmpty(thinking.Text))
                    {
                        sb.Append("[thinking]\n").Append(thinking.Text).Append('\n');
                    }

                    break;
                case ImagePart image:
                    sb.Append("[image: ").Append(image.MimeType).Append("]\n");
                    break;
                case ToolUsePart toolUse:
                    sb.Append("[tool_call: ").Append(toolUse.Name).Append("] ")
                        .Append(FormatToolArguments(toolUse.ArgumentsJson, options.ToolCallValueMaxChars))
                        .Append('\n');
                    break;
                case ToolResultPart toolResult:
                    sb.Append(toolResult.IsError ? "[tool_result error] " : "[tool_result] ")
                        .Append(toolResult.CallId).Append('\n')
                        .Append(TruncateHeadTail(toolResult.Content, options.ToolResultMaxChars, options.ToolResultHeadRatio))
                        .Append('\n');
                    break;
            }
        }

        if (sb.Length > 0 && sb[^1] == '\n')
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Splits messages into windows that each fit <paramref name="windowBudgetTokens"/> (including
    /// the <c>&lt;conversation&gt;</c> wrapper). Messages are never split across windows except when
    /// a single message alone exceeds the budget, in which case its text is truncated proportionally.
    /// At most <paramref name="maxWindows"/> windows are produced; remaining messages are elided with
    /// a trailing notice.
    /// </summary>
    public static IReadOnlyList<SummaryWindow> BuildWindows(
        IReadOnlyList<ChatMessage> messages,
        long windowBudgetTokens,
        SummarySerializeOptions? options = null,
        int maxWindows = MaxSummaryWindows)
    {
        ArgumentNullException.ThrowIfNull(messages);
        options ??= new SummarySerializeOptions();

        var result = new List<SummaryWindow>();
        if (messages.Count == 0)
        {
            return result;
        }

        var limit = Math.Max(1, maxWindows);
        var budget = Math.Max(1, windowBudgetTokens);
        var wrapper = ConversationOpen + "\n" + "\n" + ConversationClose;
        var overhead = TokenEstimator.Estimate(wrapper);
        var usable = Math.Max(1, budget - overhead);

        var blocks = new string[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            blocks[i] = messages[i] is null
                ? string.Empty
                : SerializeMessage(messages[i], options);
        }

        var index = 0;
        while (index < blocks.Length)
        {
            if (result.Count >= limit)
            {
                var remaining = blocks.Length - index;
                AppendElision(result, remaining);
                break;
            }

            var sb = new StringBuilder();
            long used = 0;
            var count = 0;
            var truncated = false;
            while (index < blocks.Length)
            {
                var block = blocks[index];
                var tokens = TokenEstimator.Estimate(block);
                if (used + tokens <= usable)
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(block);
                    used += tokens;
                    count++;
                    index++;
                    continue;
                }

                if (count == 0)
                {
                    // A single message larger than the whole window: truncate proportionally.
                    var fitted = TruncateBlockToTokens(block, usable);
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(fitted);
                    count++;
                    truncated = true;
                    index++;
                }

                break;
            }

            if (count == 0)
            {
                // Defensive: no progress possible; skip to avoid an infinite loop.
                index++;
                continue;
            }

            var text = ConversationOpen + "\n" + sb + "\n" + ConversationClose;
            result.Add(new SummaryWindow(text, count, truncated));
        }

        return result;
    }

    /// <summary>Truncates to at most <paramref name="maxChars"/> keeping head (ratio) + marker + tail.</summary>
    public static string TruncateHeadTail(
        string? text,
        int maxChars,
        double headRatio = 0.6,
        string marker = TruncatedMarker)
    {
        text ??= string.Empty;
        if (maxChars <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxChars)
        {
            return text;
        }

        if (string.IsNullOrEmpty(marker))
        {
            marker = TruncatedMarker;
        }

        var remaining = maxChars - marker.Length;
        if (remaining <= 0)
        {
            return marker.Length <= maxChars ? marker : marker[..maxChars];
        }

        var ratio = double.IsNaN(headRatio) ? 0.6 : Math.Clamp(headRatio, 0.0, 1.0);
        var head = (int)Math.Floor(remaining * ratio);
        var tail = remaining - head;
        var sb = new StringBuilder(maxChars);
        if (head > 0)
        {
            sb.Append(text, 0, head);
        }

        sb.Append(marker);
        if (tail > 0)
        {
            sb.Append(text, text.Length - tail, tail);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Builds the summarizer system prompt. The previous compaction summary (if any) is embedded as
    /// <c>&lt;previous-summary&gt;</c> instead of being passed as a conversation message.
    /// </summary>
    public static string BuildSummarySystemPrompt(
        CompactionConfig? config,
        string? focus,
        bool splitTurnPrefix,
        string? previousSummary)
    {
        var sb = new StringBuilder();
        sb.Append(splitTurnPrefix ? SplitTurnInstruction : MainInstruction);
        if (!string.IsNullOrWhiteSpace(focus))
        {
            sb.Append(" Focus especially on: ").Append(focus.Trim()).Append('.');
        }

        if (config?.CompactionInstructions is { Length: > 0 } extra && !string.IsNullOrWhiteSpace(extra))
        {
            sb.Append('\n').Append(extra.Trim());
        }

        if (!string.IsNullOrWhiteSpace(previousSummary))
        {
            sb.Append("\n\n").Append(PreviousSummaryOpen).Append('\n')
                .Append(previousSummary.Trim()).Append('\n')
                .Append(PreviousSummaryClose);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Collects file operations from tool calls in the summarized range: <c>read</c> → read,
    /// <c>write</c>/<c>edit</c> (argument <c>path</c>) → write. Repeated paths merge (read+write = RW).
    /// </summary>
    public static IReadOnlyList<FileOp> CollectFileOps(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var order = new List<string>();
        var reads = new Dictionary<string, bool>(StringComparer.Ordinal);
        var writes = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (var message in messages)
        {
            if (message is null)
            {
                continue;
            }

            foreach (var part in message.Parts)
            {
                if (part is not ToolUsePart toolUse)
                {
                    continue;
                }

                var name = toolUse.Name?.Trim().ToLowerInvariant() ?? string.Empty;
                bool isRead;
                bool isWrite;
                switch (name)
                {
                    case "read":
                        isRead = true;
                        isWrite = false;
                        break;
                    case "write":
                    case "edit":
                        isRead = false;
                        isWrite = true;
                        break;
                    default:
                        continue;
                }

                var path = ExtractToolPath(toolUse.ArgumentsJson);
                if (path is null)
                {
                    continue;
                }

                if (!reads.ContainsKey(path))
                {
                    order.Add(path);
                    reads[path] = false;
                    writes[path] = false;
                }

                if (isRead)
                {
                    reads[path] = true;
                }

                if (isWrite)
                {
                    writes[path] = true;
                }
            }
        }

        var ops = new List<FileOp>(order.Count);
        foreach (var path in order)
        {
            ops.Add(new FileOp(path, reads[path], writes[path]));
        }

        return ops;
    }

    /// <summary>
    /// Formats file operations as a <c>&lt;files&gt;</c> section grouped by directory prefix:
    /// <code>
    /// &lt;files&gt;
    /// # dir/
    /// a.cs (Read)
    /// b.cs (RW)
    /// &lt;/files&gt;
    /// </code>
    /// Returns an empty string when there are no operations. At most <paramref name="maxFiles"/>
    /// entries are listed; the remainder is summarized by an elision line.
    /// </summary>
    public static string FormatFilesSection(IReadOnlyList<FileOp> ops, int maxFiles = MaxFiles)
    {
        ArgumentNullException.ThrowIfNull(ops);
        if (ops.Count == 0)
        {
            return string.Empty;
        }

        var limit = Math.Max(1, maxFiles);
        var dirOrder = new List<string>();
        var groups = new Dictionary<string, List<FileOp>>(StringComparer.Ordinal);
        foreach (var op in ops)
        {
            var normalized = NormalizePath(op.Path);
            if (normalized.Length == 0)
            {
                continue;
            }

            var dir = GetDirectory(normalized);
            if (!groups.TryGetValue(dir, out var list))
            {
                list = [];
                groups[dir] = list;
                dirOrder.Add(dir);
            }

            list.Add(op with { Path = normalized });
        }

        if (dirOrder.Count == 0)
        {
            return string.Empty;
        }

        var total = 0;
        foreach (var dir in dirOrder)
        {
            total += groups[dir].Count;
        }

        var sb = new StringBuilder();
        sb.Append("<files>\n");
        var emitted = 0;
        foreach (var dir in dirOrder)
        {
            if (emitted >= limit)
            {
                break;
            }

            if (dir.Length > 0)
            {
                sb.Append("# ").Append(dir).Append("/\n");
            }

            foreach (var op in groups[dir])
            {
                if (emitted >= limit)
                {
                    break;
                }

                var label = op.Read && op.Write ? "RW" : op.Read ? "Read" : "Write";
                sb.Append(GetFileName(op.Path)).Append(" (").Append(label).Append(")\n");
                emitted++;
            }
        }

        if (total > emitted)
        {
            sb.Append("[…").Append((total - emitted).ToString(CultureInfo.InvariantCulture)).Append(" files elided…]\n");
        }

        sb.Append("</files>");
        return sb.ToString();
    }

    private static void AppendElision(List<SummaryWindow> windows, int remaining)
    {
        if (windows.Count == 0)
        {
            return;
        }

        var last = windows[^1];
        var note = "\n[… " + remaining.ToString(CultureInfo.InvariantCulture) + " messages truncated …]";
        var text = last.Text.EndsWith(ConversationClose, StringComparison.Ordinal)
            ? last.Text[..^ConversationClose.Length] + note + "\n" + ConversationClose
            : last.Text + note;
        windows[^1] = last with
        {
            Text = text,
            Truncated = true,
            ElidedMessages = last.ElidedMessages + remaining,
        };
    }

    private static string TruncateBlockToTokens(string block, long maxTokens)
    {
        if (TokenEstimator.Estimate(block) <= maxTokens)
        {
            return block;
        }

        var marker = "\n" + TruncatedMarker;
        var markerTokens = TokenEstimator.Estimate(marker);
        var budget = maxTokens - markerTokens;
        if (budget <= 0)
        {
            return TruncatedMarker;
        }

        var lo = 0;
        var hi = block.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo + 1) / 2);
            if (TokenEstimator.Estimate(block[..mid]) <= budget)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo <= 0 ? TruncatedMarker : block[..lo] + marker;
    }

    private static string RoleLabel(ChatRole role) => role switch
    {
        ChatRole.User => "user",
        ChatRole.Assistant => "assistant",
        ChatRole.System => "system",
        ChatRole.Tool => "tool",
        _ => "user",
    };

    private static string FormatToolArguments(string? argumentsJson, int maxValueChars)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return "{}";
        }

        var limit = Math.Max(16, maxValueChars);
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                WriteTruncatedValue(writer, doc.RootElement, limit, 0);
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException)
        {
            return TruncateHeadTail(argumentsJson, Math.Max(limit, 64), 0.6);
        }
    }

    private static void WriteTruncatedValue(Utf8JsonWriter writer, JsonElement element, int maxChars, int depth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                if (depth < 8)
                {
                    foreach (var property in element.EnumerateObject())
                    {
                        writer.WritePropertyName(property.Name);
                        WriteTruncatedValue(writer, property.Value, maxChars, depth + 1);
                    }
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                if (depth < 8)
                {
                    foreach (var item in element.EnumerateArray())
                    {
                        WriteTruncatedValue(writer, item, maxChars, depth + 1);
                    }
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(TruncateHeadTail(element.GetString(), maxChars, 0.6));
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }

    private static string? ExtractToolPath(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!doc.RootElement.TryGetProperty("path", out var pathElement)
                || pathElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var path = pathElement.GetString();
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var normalized = NormalizePath(path);
            return normalized.Length == 0 ? null : normalized;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string NormalizePath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    private static string GetDirectory(string normalizedPath)
    {
        var slash = normalizedPath.LastIndexOf('/');
        return slash > 0 ? normalizedPath[..slash] : string.Empty;
    }

    private static string GetFileName(string normalizedPath)
    {
        var slash = normalizedPath.LastIndexOf('/');
        return slash < 0 ? normalizedPath : normalizedPath[(slash + 1)..];
    }
}
