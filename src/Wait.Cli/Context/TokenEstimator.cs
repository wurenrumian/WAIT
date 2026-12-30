using System.Globalization;

namespace Wait.Cli.Context;

/// <summary>
/// Heuristic token estimator used when provider usage is unavailable.
/// ASCII text ≈ 4 chars/token; non-ASCII characters ≈ 1 token each; small per-message framing overhead.
/// </summary>
public static class TokenEstimator
{
    public static long Estimate(string? text)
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

    public static long EstimatePart(Providers.ContentPart part)
    {
        return part switch
        {
            Providers.TextPart t => Estimate(t.Text),
            Providers.ThinkingPart t => Estimate(t.Text) + 16,
            Providers.ImagePart => 1024,
            Providers.ToolUsePart u => Estimate(u.ArgumentsJson) + Estimate(u.Name) + 8,
            Providers.ToolResultPart r => Estimate(r.Content) + 8 + (r.Images?.Count ?? 0) * 1024L,
            _ => 0,
        };
    }

    public static long EstimateMessage(Providers.ChatMessage message)
    {
        long total = 4;
        foreach (var part in message.Parts)
        {
            total += EstimatePart(part);
        }

        return total;
    }

    public static long EstimateMessages(IEnumerable<Providers.ChatMessage> messages, string? systemPrompt = null)
    {
        long total = Estimate(systemPrompt);
        foreach (var message in messages)
        {
            total += EstimateMessage(message);
        }

        return total;
    }

    public static string Format(int tokens) => tokens.ToString(CultureInfo.InvariantCulture);
}
