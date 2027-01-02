using Wait.Cli.Context;
using Wait.Cli.Dialect;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

/// <summary>
/// Handles local slash commands (/model, /context, /shake, /compact). Stateless: all session
/// mutations and output go through <see cref="SlashCommandContext"/>.
/// </summary>
public sealed class SlashCommandRouter
{
    /// <summary>True when <paramref name="userText"/> starts with one of the local session commands handled here.</summary>
    public static bool IsBuiltin(string userText)
    {
        if (string.IsNullOrEmpty(userText) || userText[0] != '/')
        {
            return false;
        }

        var commandLine = userText.Split('\n', 2)[0].Trim();
        return commandLine == "/model" || commandLine.StartsWith("/model ", StringComparison.Ordinal) ||
               commandLine == "/context" ||
               commandLine == "/shake" || commandLine.StartsWith("/shake ", StringComparison.Ordinal) ||
               commandLine == "/compact" || commandLine.StartsWith("/compact ", StringComparison.Ordinal);
    }

    public static async Task<bool> TryHandleAsync(string userText, SlashCommandContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(userText);
        ArgumentNullException.ThrowIfNull(ctx);

        var commandLine = userText.Split('\n', 2)[0].Trim();
        if (commandLine == "/model" || commandLine.StartsWith("/model ", StringComparison.Ordinal))
        {
            var arg = commandLine.Length > 6 ? commandLine[6..].Trim() : string.Empty;
            if (string.IsNullOrEmpty(arg))
            {
                await ctx.SendTextAsync($"Current model: {ctx.CurrentModelId()}", ct).ConfigureAwait(false);
                return true;
            }

            if (ctx.TryApplyModel(arg))
            {
                await ctx.SendTextAsync(ctx.Dialect.FormatModelSetReply(ctx.CurrentModelId()), ct).ConfigureAwait(false);
                // Reasoning effort options and the context window may differ per model.
                await ctx.SendConfigOptionsAsync(ct).ConfigureAwait(false);
                await ctx.SendUsageUpdateAsync(true, ct).ConfigureAwait(false);
            }
            else
            {
                await ctx.SendTextAsync(ctx.Dialect.FormatUnknownModelReply(arg), ct).ConfigureAwait(false);
            }

            return true;
        }

        if (commandLine == "/context")
        {
            await ctx.SendTextAsync(ctx.BuildContextReport(), ct).ConfigureAwait(false);
            return true;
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
                await ctx.SendTextAsync(
                    $"Unknown shake mode: {arg}. Usage: /shake [elide|images|thinking|16k|4k]",
                    ct).ConfigureAwait(false);
                return true;
            }

            var view = ctx.BuildViewMessages();
            var before = TokenEstimator.EstimateMessages(view) + ctx.SystemEstimateTokens;
            var planned = ctx.PlanShake(view, ctx.ExistingReductions, mode, protectRecentTokens);
            ctx.ApplyReductions(planned);

            var afterView = ctx.BuildViewMessages();
            var after = TokenEstimator.EstimateMessages(afterView) + ctx.SystemEstimateTokens;
            await ctx.SendTextAsync(
                planned.Count == 0
                    ? "Nothing to shake."
                    : $"Shaken: saved {Math.Max(0, before - after)} tokens ({planned.Count} reductions). Estimated context: {after} tokens.",
                ct).ConfigureAwait(false);
            if (planned.Count > 0)
            {
                await ctx.SendUsageUpdateAsync(true, ct).ConfigureAwait(false);
            }

            return true;
        }

        if (commandLine == "/compact" || commandLine.StartsWith("/compact ", StringComparison.Ordinal))
        {
            var focus = commandLine.Length > 8 ? commandLine[8..].Trim() : null;
            var reply = await ctx.CompactAsync(focus, ct).ConfigureAwait(false);
            if (reply is not null)
            {
                await ctx.SendTextAsync(reply, ct).ConfigureAwait(false);
            }

            return true;
        }

        return false;
    }
}

/// <summary>Per-turn ports and session state needed by <see cref="SlashCommandRouter"/>.</summary>
public sealed class SlashCommandContext
{
    public required string SessionId { get; init; }
    public required IAcpDialect Dialect { get; init; }
    public required Func<string> CurrentModelId { get; init; }
    public required Func<string, bool> TryApplyModel { get; init; }
    public required Func<string> BuildContextReport { get; init; }
    public required Func<IReadOnlyList<ChatMessage>> BuildViewMessages { get; init; }
    public required IReadOnlyList<ReductionEntry> ExistingReductions { get; init; }
    public required Func<IReadOnlyList<ChatMessage>, IReadOnlyList<ReductionEntry>, ShakeMode, long, IReadOnlyList<ReductionEntry>> PlanShake { get; init; }
    public required Action<IReadOnlyList<ReductionEntry>> ApplyReductions { get; init; }
    public required long SystemEstimateTokens { get; init; }
    public required Func<bool, CancellationToken, Task> SendUsageUpdateAsync { get; init; }
    public required Func<string, CancellationToken, Task> SendTextAsync { get; init; }
    public required Func<string?, CancellationToken, Task<string?>> CompactAsync { get; init; }

    /// <summary>Pushes the model's configOptions (e.g. effort) after a local /model switch.</summary>
    public Func<CancellationToken, Task> SendConfigOptionsAsync { get; init; } = static _ => Task.CompletedTask;
}
