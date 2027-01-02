using System.Text;
using System.Text.Json;
using Wait.Cli.Context;
using Wait.Cli.Protocol;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>
/// Bounds ACP tool display frames before they reach the NDJSON transport. The transport enforces a
/// hard 16 MiB line cap; display frames are fitted below it by dropping redundant payloads
/// (images, rawOutput, oversized diff/text bodies) while preserving call id, status, errors and a
/// readable summary. The model view and session storage are never modified here.
/// </summary>
internal static class ToolDisplayBudget
{
    internal const int MaxFrameBytes = 12 * 1024 * 1024;

    private static readonly byte[] ToolUpdateEnvelopePrefix =
        Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":");

    private static readonly byte[] PermissionRequestEnvelopeOverhead =
        Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":\"w8-999999999\",\"method\":\"session/request_permission\",\"params\":}");

    internal static int EstimatedToolUpdateBytes(string sessionId, AcpToolCallUpdate update)
    {
        var paramsBytes = JsonSerializer.SerializeToUtf8Bytes(
            new ToolSessionUpdateNotification(sessionId, update),
            AcpJsonContext.Default.ToolSessionUpdateNotification);
        return ToolUpdateEnvelopePrefix.Length + paramsBytes.Length + 2; // "}\n"
    }

    internal static int EstimatedPermissionRequestBytes(string sessionId, RequestPermissionParams request)
    {
        var paramsBytes = JsonSerializer.SerializeToUtf8Bytes(
            request with { SessionId = sessionId },
            AcpJsonContext.Default.RequestPermissionParams);
        return PermissionRequestEnvelopeOverhead.Length + paramsBytes.Length;
    }

    internal static AcpToolCallUpdate FitToolUpdate(
        string sessionId,
        AcpToolCallUpdate update,
        TraceLogger? trace,
        int maxFrameBytes = MaxFrameBytes)
    {
        var originalBytes = EstimatedToolUpdateBytes(sessionId, update);
        if (originalBytes <= maxFrameBytes)
        {
            return update;
        }

        AcpToolCallUpdate current = update;

        // 1. Drop inline image blocks (base64 is the largest and least essential display payload).
        current = current with { Content = FilterContent(current.Content, keepImages: false, keepDiffs: true) };
        if (Fits(sessionId, current, maxFrameBytes, out var bytes))
        {
            return LogFit(trace, update.ToolCallId, originalBytes, bytes, "images omitted", current);
        }

        // 2. Drop rawOutput (structured/shell payloads already appear in the model-visible text).
        current = current with { RawOutput = null };
        if (Fits(sessionId, current, maxFrameBytes, out bytes))
        {
            return LogFit(trace, update.ToolCallId, originalBytes, bytes, "images/rawOutput omitted", current);
        }

        // 2b. Drop oversized rawInput (e.g. multi-megabyte write/edit arguments) when needed.
        if (current.RawInput.HasValue)
        {
            current = current with { RawInput = null };
            if (Fits(sessionId, current, maxFrameBytes, out bytes))
            {
                return LogFit(trace, update.ToolCallId, originalBytes, bytes, "rawInput omitted", current);
            }
        }

        // 3. Shrink text and diff payloads.
        current = current with
        {
            Content = TruncateContent(current.Content, maxTextChars: 256 * 1024, maxDiffChars: 256 * 1024, keepDiffs: true),
        };
        if (Fits(sessionId, current, maxFrameBytes, out bytes))
        {
            return LogFit(trace, update.ToolCallId, originalBytes, bytes, "content truncated", current);
        }

        current = current with
        {
            Content = TruncateContent(current.Content, maxTextChars: 16 * 1024, maxDiffChars: 16 * 1024, keepDiffs: true),
        };
        if (Fits(sessionId, current, maxFrameBytes, out bytes))
        {
            return LogFit(trace, update.ToolCallId, originalBytes, bytes, "content heavily truncated", current);
        }

        current = current with
        {
            Content = FilterContent(current.Content, keepImages: false, keepDiffs: false),
        };
        current = current with
        {
            Content = TruncateContent(current.Content, maxTextChars: 8 * 1024, maxDiffChars: 0, keepDiffs: false),
        };
        if (Fits(sessionId, current, maxFrameBytes, out bytes))
        {
            return LogFit(trace, update.ToolCallId, originalBytes, bytes, "diffs omitted", current);
        }

        // 4. Last resort: keep identity/status/locations and a short summary.
        var summary = $"[tool display omitted: {originalBytes} bytes exceeded the {maxFrameBytes} byte frame budget]";
        current = current with
        {
            RawInput = null,
            RawOutput = null,
            Content =
            [
                new AcpToolContentItem("content", new AcpContentBlock("text", Text: summary)),
            ],
        };
        bytes = EstimatedToolUpdateBytes(sessionId, current);
        return LogFit(trace, update.ToolCallId, originalBytes, bytes, "summary only", current);
    }

    internal static RequestPermissionParams FitPermissionRequest(
        string sessionId,
        RequestPermissionParams request,
        TraceLogger? trace,
        int maxFrameBytes = MaxFrameBytes)
    {
        var originalBytes = EstimatedPermissionRequestBytes(sessionId, request);
        if (originalBytes <= maxFrameBytes)
        {
            return request;
        }

        var toolCall = request.ToolCall;
        toolCall = toolCall with { Content = FilterContent(toolCall.Content, keepImages: false, keepDiffs: true) };
        var current = request with { ToolCall = toolCall };
        if (FitsPermission(sessionId, current, maxFrameBytes, out var bytes))
        {
            return LogPermissionFit(trace, toolCall.ToolCallId, originalBytes, bytes, "images omitted", current);
        }

        toolCall = toolCall with
        {
            Content = TruncateContent(toolCall.Content, maxTextChars: 256 * 1024, maxDiffChars: 256 * 1024, keepDiffs: true),
        };
        current = request with { ToolCall = toolCall };
        if (FitsPermission(sessionId, current, maxFrameBytes, out bytes))
        {
            return LogPermissionFit(trace, toolCall.ToolCallId, originalBytes, bytes, "preview truncated", current);
        }

        toolCall = toolCall with
        {
            RawInput = null,
            Content = TruncateContent(toolCall.Content, maxTextChars: 16 * 1024, maxDiffChars: 16 * 1024, keepDiffs: true),
        };
        current = request with { ToolCall = toolCall };
        if (FitsPermission(sessionId, current, maxFrameBytes, out bytes))
        {
            return LogPermissionFit(trace, toolCall.ToolCallId, originalBytes, bytes, "preview heavily truncated", current);
        }

        // Preserve an explicit truncation warning: an approval prompt must never silently pretend
        // the preview is complete when diffs had to be dropped for the frame budget.
        var summary = $"[preview omitted: {originalBytes} bytes exceeded the {maxFrameBytes} byte frame budget; ask again or narrow the operation]";
        toolCall = toolCall with
        {
            RawInput = null,
            Content =
            [
                new AcpToolContentItem("content", new AcpContentBlock("text", Text: summary)),
            ],
        };
        current = request with { ToolCall = toolCall };
        bytes = EstimatedPermissionRequestBytes(sessionId, current);
        return LogPermissionFit(trace, toolCall.ToolCallId, originalBytes, bytes, "summary only", current);
    }

    private static bool Fits(string sessionId, AcpToolCallUpdate update, int maxFrameBytes, out int bytes)
    {
        bytes = EstimatedToolUpdateBytes(sessionId, update);
        return bytes <= maxFrameBytes;
    }

    private static bool FitsPermission(string sessionId, RequestPermissionParams request, int maxFrameBytes, out int bytes)
    {
        bytes = EstimatedPermissionRequestBytes(sessionId, request);
        return bytes <= maxFrameBytes;
    }

    private static AcpToolCallUpdate LogFit(
        TraceLogger? trace,
        string? callId,
        int originalBytes,
        int fittedBytes,
        string action,
        AcpToolCallUpdate fitted)
    {
        trace?.Log("display", $"tool update {callId}: frame {originalBytes}B -> {fittedBytes}B ({action})");
        return fitted;
    }

    private static RequestPermissionParams LogPermissionFit(
        TraceLogger? trace,
        string? callId,
        int originalBytes,
        int fittedBytes,
        string action,
        RequestPermissionParams fitted)
    {
        trace?.Log("display", $"permission request {callId}: frame {originalBytes}B -> {fittedBytes}B ({action})");
        return fitted;
    }

    private static List<AcpToolContentItem>? FilterContent(
        List<AcpToolContentItem>? content,
        bool keepImages,
        bool keepDiffs)
    {
        if (content is null)
        {
            return null;
        }

        var result = new List<AcpToolContentItem>(content.Count);
        foreach (var item in content)
        {
            if (item.Type == "diff")
            {
                if (keepDiffs)
                {
                    result.Add(item);
                }

                continue;
            }

            if (!keepImages &&
                item.Type == "content" &&
                item.Content is { Type: "image" })
            {
                continue;
            }

            result.Add(item);
        }

        return result;
    }

    private static List<AcpToolContentItem>? TruncateContent(
        List<AcpToolContentItem>? content,
        int maxTextChars,
        int maxDiffChars,
        bool keepDiffs)
    {
        if (content is null)
        {
            return null;
        }

        var result = new List<AcpToolContentItem>(content.Count);
        foreach (var item in content)
        {
            if (item.Type == "diff")
            {
                if (!keepDiffs)
                {
                    continue;
                }

                result.Add(item with
                {
                    OldText = Truncate(item.OldText, maxDiffChars, "[diff truncated]"),
                    NewText = Truncate(item.NewText, maxDiffChars, "[diff truncated]"),
                });
                continue;
            }

            if (item.Content is { Type: "text", Text: not null } block)
            {
                var truncated = Truncate(block.Text, maxTextChars, "[tool output truncated for display]");
                if (truncated != block.Text)
                {
                    result.Add(item with { Content = block with { Text = truncated } });
                    continue;
                }
            }

            result.Add(item);
        }

        return result;
    }

    private static string? Truncate(string? value, int maxChars, string marker)
    {
        if (value is null || maxChars <= 0 || value.Length <= maxChars)
        {
            return value;
        }

        return SessionFormat.SafePrefix(value, maxChars) + "\n" + marker;
    }
}
