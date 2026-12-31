namespace Wait.Cli.Providers;

/// <summary>
/// Fits a request's output cap to the model context window so prompt + max_tokens never
/// exceeds the window before compaction kicks in. Pure local estimate: ASCII ≈ 4 chars/token,
/// non-ASCII ≈ 1 token/char, plus per-message/tool/system framing and a 10% tokenizer margin.
/// </summary>
public static class OutputBudget
{
    public const int MinFittedOutputTokens = 1024;
    public const int MessageFramingTokens = 16;
    public const int OutputFitHeadroomTokens = 64;

    /// <summary>Local prompt token estimate (system + messages + tools, framing included, no margin).</summary>
    public static long EstimatePromptTokens(ModelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        long total = EstimateText(request.SystemPrompt) + MessageFramingTokens;

        if (request.Messages is { } messages)
        {
            foreach (var message in messages)
            {
                if (message is null)
                {
                    continue;
                }

                total += MessageFramingTokens;
                if (message.Parts is null)
                {
                    continue;
                }

                foreach (var part in message.Parts)
                {
                    total += EstimatePart(part);
                }
            }
        }

        if (request.Tools is { } tools)
        {
            foreach (var tool in tools)
            {
                if (tool is null)
                {
                    continue;
                }

                total += MessageFramingTokens
                    + EstimateText(tool.Name)
                    + EstimateText(tool.Description)
                    + EstimateText(tool.ParametersJsonSchema);
            }
        }

        return total;
    }

    /// <summary>
    /// Returns the max output tokens to send. Unchanged when the model declares no window
    /// (<c>ContextWindow &lt;= 0</c>), when no positive cap is requested, or when the requested
    /// cap already fits. Otherwise lowers to <c>window - paddedPrompt - 64</c>, never below 1024.
    /// </summary>
    public static int? FitMaxTokens(ModelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var requested = request.MaxOutputTokens ?? request.Model.MaxOutput;
        if (requested <= 0)
        {
            return null;
        }

        var requestedInt = ClampToInt(requested);
        var window = request.Model.ContextWindow;
        if (window <= 0)
        {
            return requestedInt;
        }

        var estimated = EstimatePromptTokens(request);
        var padded = estimated + estimated / 10;
        if (padded + requested + OutputFitHeadroomTokens <= window)
        {
            return requestedInt;
        }

        var available = window - padded - OutputFitHeadroomTokens;
        if (available < MinFittedOutputTokens)
        {
            return MinFittedOutputTokens;
        }

        return available > int.MaxValue ? int.MaxValue : (int)available;
    }

    private static int ClampToInt(long value) => value >= int.MaxValue ? int.MaxValue : (int)value;

    private static long EstimatePart(ContentPart? part) => part switch
    {
        TextPart t => EstimateText(t.Text),
        ThinkingPart t => EstimateText(t.Text),
        ImagePart => 1024,
        ToolUsePart u => EstimateText(u.Name) + EstimateText(u.ArgumentsJson),
        ToolResultPart r => EstimateText(r.Content) + (r.Images?.Count ?? 0) * 1024L,
        _ => 0,
    };

    // ASCII: ceil(chars/4); non-ASCII: 1 token per UTF-16 char (CJK etc.).
    private static long EstimateText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        long ascii = 0;
        long nonAscii = 0;
        foreach (var c in text)
        {
            if (c < 0x80)
            {
                ascii++;
            }
            else
            {
                nonAscii++;
            }
        }

        return (ascii + 3) / 4 + nonAscii;
    }
}
