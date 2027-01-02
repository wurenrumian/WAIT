using System.Text;

namespace Wait.Cli.Session;

/// <summary>
/// Bounded aggregate result formatting for task batches: each item keeps identity, status and
/// usage; summaries are capped per item (2 KiB) and per batch (8 KiB) with larger full text
/// spilled once through the parent's OverflowStore.
/// </summary>
internal static class SubagentResults
{
    public const int PerItemSummaryBytes = 2048;
    public const int BatchBytes = 8192;

    public static (string Output, bool AllFailed) Format(
        IReadOnlyList<RunSnapshot> snapshots,
        Func<string, string?>? writeOverflow)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        var first = Build(snapshots, perItemBudget: PerItemSummaryBytes, overflowUri: null, out var truncated);
        if (!truncated && Encoding.UTF8.GetByteCount(first) <= BatchBytes)
        {
            return (first, AllFailed(snapshots));
        }

        string? uri = null;
        try
        {
            uri = writeOverflow?.Invoke(BuildFull(snapshots));
        }
        catch
        {
            // Spilling is best-effort; the bounded preview still keeps identity and status.
        }

        var bounded = Build(snapshots, perItemBudget: -1, overflowUri: uri, out _);
        return (bounded, AllFailed(snapshots));
    }

    private static bool AllFailed(IReadOnlyList<RunSnapshot> snapshots) =>
        snapshots.All(static snapshot => snapshot.State != RunState.Completed);

    private static string BuildFull(IReadOnlyList<RunSnapshot> snapshots)
    {
        var builder = new StringBuilder();
        foreach (var snapshot in snapshots)
        {
            AppendItem(builder, snapshot, int.MaxValue);
            builder.Append('\n');
        }

        return builder.ToString();
    }

    private static string Build(
        IReadOnlyList<RunSnapshot> snapshots,
        int perItemBudget,
        string? overflowUri,
        out bool truncated)
    {
        truncated = false;
        var footer = overflowUri is null
            ? string.Empty
            : $"[complete subagent results: {overflowUri}]";

        var headers = new string[snapshots.Count];
        var headerBytes = 0;
        for (var i = 0; i < snapshots.Count; i++)
        {
            headers[i] = FormatHeader(snapshots[i]);
            headerBytes += Encoding.UTF8.GetByteCount(headers[i]) + 2; // newline + separator
        }

        var budget = perItemBudget;
        if (budget < 0)
        {
            var available = BatchBytes - headerBytes - Encoding.UTF8.GetByteCount(footer) - 8;
            budget = Math.Max(0, Math.Min(PerItemSummaryBytes, snapshots.Count == 0 ? 0 : available / snapshots.Count));
        }

        var builder = new StringBuilder();
        for (var i = 0; i < snapshots.Count; i++)
        {
            var snapshot = snapshots[i];
            if (i > 0)
            {
                builder.Append('\n');
            }

            builder.Append(headers[i]).Append('\n');
            var body = BodyFor(snapshot);
            if (body.Length > 0)
            {
                var clipped = TruncateUtf8(body, budget, out var clippedAny);
                truncated |= clippedAny;
                if (clipped.Length > 0)
                {
                    builder.Append(clipped).Append('\n');
                }
            }
        }

        if (footer.Length > 0)
        {
            builder.Append('\n').Append(footer);
        }

        return builder.ToString();
    }

    private static string FormatHeader(RunSnapshot snapshot)
    {
        var builder = new StringBuilder();
        builder.Append("run ").Append(snapshot.RunId)
            .Append(" | ").Append(snapshot.Name)
            .Append(" | ").Append(snapshot.Agent)
            .Append(" | ").Append(snapshot.Status);
        if (!string.IsNullOrWhiteSpace(snapshot.Reason))
        {
            builder.Append(" (").Append(snapshot.Reason).Append(')');
        }

        builder.Append(" | in=").Append(snapshot.InputTokens).Append(" out=").Append(snapshot.OutputTokens);
        if (snapshot.State != RunState.Completed && !string.IsNullOrWhiteSpace(snapshot.Error) &&
            !string.Equals(snapshot.Error, snapshot.Reason, StringComparison.Ordinal))
        {
            builder.Append(" | error=").Append(snapshot.Error.Length > 160 ? snapshot.Error[..160] + "…" : snapshot.Error);
        }

        return builder.ToString();
    }

    private static string BodyFor(RunSnapshot snapshot)
    {
        if (snapshot.State == RunState.Completed)
        {
            return string.IsNullOrWhiteSpace(snapshot.Summary) ? "(no output)" : snapshot.Summary;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.Error))
        {
            return snapshot.Error;
        }

        return snapshot.Reason ?? string.Empty;
    }

    private static void AppendItem(StringBuilder builder, RunSnapshot snapshot, int budget)
    {
        builder.Append(FormatHeader(snapshot)).Append('\n');
        var body = BodyFor(snapshot);
        if (body.Length > 0)
        {
            builder.Append(TruncateUtf8(body, budget, out _)).Append('\n');
        }
    }

    /// <summary>Cuts text to at most <paramref name="maxBytes"/> UTF-8 bytes without splitting runes.</summary>
    internal static string TruncateUtf8(string text, int maxBytes, out bool truncated)
    {
        truncated = false;
        if (string.IsNullOrEmpty(text) || maxBytes <= 0)
        {
            truncated = !string.IsNullOrEmpty(text) && maxBytes <= 0;
            return string.Empty;
        }

        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        truncated = true;
        const string suffix = "…";
        var suffixBytes = Encoding.UTF8.GetByteCount(suffix);
        var budget = Math.Max(0, maxBytes - suffixBytes);
        var builder = new StringBuilder();
        var used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (used + runeBytes > budget)
            {
                break;
            }

            builder.Append(rune.ToString());
            used += runeBytes;
        }

        builder.Append('…');
        return builder.ToString();
    }
}
