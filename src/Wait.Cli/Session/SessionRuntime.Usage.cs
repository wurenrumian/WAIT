using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Dialect;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Tools;
using Wait.Cli.Tools.CodeMode;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

public sealed partial class SessionRuntime
{
    private static SessionUsage ToSessionUsage(UsageEvent usage)
    {
        var cacheRead = usage.CacheReadTokens ?? 0;
        var cacheWrite = usage.CacheWriteTokens ?? 0;
        return new SessionUsage
        {
            Input = usage.InputTokens,
            Output = usage.OutputTokens,
            CacheRead = cacheRead,
            CacheWrite = cacheWrite,
            TotalTokens = usage.InputTokens + usage.OutputTokens + cacheRead + cacheWrite,
        };
    }

    private static bool IsIncompleteEmptyResponse(
        string stopReason,
        string text,
        List<SessionToolCall> toolCalls) =>
        stopReason is "max_tokens" or "length"
        && string.IsNullOrEmpty(text)
        && toolCalls.Count == 0;

    private static string MapSessionStopReason(string stopReason) => stopReason switch
    {
        "tool_use" or "toolUse" => "toolUse",
        "max_tokens" or "length" => "length",
        "cancelled" or "canceled" or "aborted" => "aborted",
        "error" or "refusal" => "error",
        _ => "stop",
    };

    private static string NormalizeStopReason(string stopReason, ResolvedModel model) => stopReason switch
    {
        "max_tokens" => "max_tokens",
        "refusal" => "refusal",
        "cancelled" => "cancelled",
        _ => model is not null ? "end_turn" : "end_turn",
    };

    /// <summary>Push the current context usage estimate (used by session/new and session/load snapshots).</summary>
    public Task SendUsageSnapshotAsync(CancellationToken ct) =>
        SendUsageUpdateAsync(ct, useEstimate: true);

    private async Task SendUsageUpdateAsync(CancellationToken ct, bool useEstimate = false)
    {
        var window = _model?.ContextWindow ?? 200_000;
        var hasReportedUsage = _lastInputTokens > 0 || _lastOutputTokens > 0 || _lastCacheReadTokens > 0 || _lastCacheWriteTokens > 0;
        long used;
        if (!useEstimate && hasReportedUsage)
        {
            used = _lastInputTokens + _lastOutputTokens + _lastCacheReadTokens + _lastCacheWriteTokens;
        }
        else
        {
            used = EstimateCurrentContextTokens();
        }

        used = Math.Max(0, used);
        var size = Math.Max(1, window);
        if (used == _lastSentUsageUsed && size == _lastSentUsageSize)
        {
            return;
        }

        _lastSentUsageUsed = used;
        _lastSentUsageSize = size;
        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "usage_update",
            Used: used,
            Size: size), ct).ConfigureAwait(false);
    }

    private async Task SendTitleIfNeededAsync(string userPrompt, CancellationToken ct)
    {
        if (_titleSet)
        {
            return;
        }

        _titleSet = true;
        var title = TruncateTitle(userPrompt.Replace('\n', ' ').Trim(), 80);
        if (title.Length == 0)
        {
            title = "New session";
        }

        _store.AppendTitleChange(title, "auto");
        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "session_info_update",
            Title: title,
            UpdatedAt: _time.GetUtcNow().ToString("O")), ct).ConfigureAwait(false);
    }

    private async Task SendTextAsync(string text, CancellationToken ct)
    {
        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "agent_message_chunk",
            Content: new AcpContentBlock("text", Text: text)), ct).ConfigureAwait(false);
    }

    private static string ExtractPromptText(List<AcpContentBlock> blocks) =>
        blocks.Count == 0
            ? string.Empty
            : string.Join("\n", blocks.Where(b => b.Type == "text" && b.Text is not null).Select(b => b.Text));
}
