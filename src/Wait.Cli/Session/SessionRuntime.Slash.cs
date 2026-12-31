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
    // ---------------- slash commands ----------------

    private async Task<string?> TryHandleSlashAsync(string text, CancellationToken ct)
    {
        var commandLine = text.Split('\n', 2)[0].Trim();
        if (commandLine == "/model" || commandLine.StartsWith("/model ", StringComparison.Ordinal))
        {
            var arg = commandLine.Length > 6 ? commandLine[6..].Trim() : string.Empty;
            var reply = string.IsNullOrEmpty(arg)
                ? $"Current model: {_modelId}"
                : TryApplyModelForSlash(arg)
                    ? _svc.Dialect.FormatModelSetReply(_modelId)
                    : _svc.Dialect.FormatUnknownModelReply(arg);
            await SendTextAsync(reply, ct).ConfigureAwait(false);
            return "end_turn";
        }

        if (commandLine == "/context")
        {
            await SendTextAsync(BuildContextReport(), ct).ConfigureAwait(false);
            return "end_turn";
        }

        if (commandLine == "/shake" || commandLine.StartsWith("/shake ", StringComparison.Ordinal))
        {
            var arg = commandLine.Length > 6 ? commandLine[6..].Trim().ToLowerInvariant() : string.Empty;
            var mode = ShakeMode.All;
            var protectRecentTokens = 20000L;
            var invalid = false;
            switch (arg)
            {
                case "" or "all":
                    break;
                case "elide":
                    mode = ShakeMode.Elide;
                    break;
                case "images":
                    mode = ShakeMode.Images;
                    break;
                case "thinking":
                    mode = ShakeMode.Thinking;
                    break;
                case "16k":
                    protectRecentTokens = 16000;
                    break;
                case "4k":
                    protectRecentTokens = 4000;
                    break;
                default:
                    invalid = true;
                    break;
            }

            if (invalid)
            {
                await SendTextAsync(
                    $"Unknown shake mode: {arg}. Usage: /shake [elide|images|thinking|16k|4k]",
                    ct).ConfigureAwait(false);
                return "end_turn";
            }

            var view = BuildViewMessages();
            var before = TokenEstimator.EstimateMessages(view) + _systemEstimateTokens;
            var planned = _planner.PlanShake(view, _reductions, mode, protectRecentTokens);
            foreach (var entry in planned)
            {
                _store.AppendReduction(entry);
                _reductions.Add(entry);
            }

            if (planned.Count > 0)
            {
                _lastReductionAt = _time.GetUtcNow();
                InvalidateContextAnchor();
                MarkActivity();
            }

            var afterView = BuildViewMessages();
            var after = TokenEstimator.EstimateMessages(afterView) + _systemEstimateTokens;
            await SendTextAsync(
                planned.Count == 0
                    ? "Nothing to shake."
                    : $"Shaken: saved {Math.Max(0, before - after)} tokens ({planned.Count} reductions). Estimated context: {after} tokens.",
                ct).ConfigureAwait(false);
            if (planned.Count > 0)
            {
                await SendUsageUpdateAsync(ct, useEstimate: true).ConfigureAwait(false);
            }

            return "end_turn";
        }

        if (commandLine == "/compact" || commandLine.StartsWith("/compact ", StringComparison.Ordinal))
        {
            var focus = commandLine.Length > 8 ? commandLine[8..].Trim() : null;
            var reply = await CompactAsync(manual: true, focus, ct).ConfigureAwait(false);
            if (reply is not null)
            {
                await SendTextAsync(reply, ct).ConfigureAwait(false);
            }

            return "end_turn";
        }

        return null;
    }
}
