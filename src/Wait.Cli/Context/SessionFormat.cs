using System.Text.Json;

namespace Wait.Cli.Context;

/// <summary>
/// Shared text/path helpers used by context policies and session formatting. All slicing helpers keep
/// surrogate pairs intact so truncated snippets never contain lone UTF-16 surrogates.
/// </summary>
internal static class SessionFormat
{
    private static readonly string[] ToolPathKeys = ["path", "filePath", "file_path", "file"];

    /// <summary>Extracts a tool-call path argument from any of the supported key spellings.</summary>
    public static bool TryExtractToolPath(string? argumentsJson, out string? path)
    {
        path = null;
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var key in ToolPathKeys)
            {
                if (document.RootElement.TryGetProperty(key, out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    var candidate = value.GetString();
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        path = candidate;
                        return true;
                    }
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Largest prefix length &lt;= <paramref name="maxChars"/> that does not split a surrogate pair.</summary>
    public static int SafeCutEnd(string text, int maxChars)
    {
        if (maxChars <= 0)
        {
            return 0;
        }

        if (maxChars >= text.Length)
        {
            return text.Length;
        }

        if (char.IsHighSurrogate(text[maxChars - 1]) && char.IsLowSurrogate(text[maxChars]))
        {
            return maxChars - 1;
        }

        return maxChars;
    }

    public static string SafePrefix(string text, int maxChars)
    {
        if (maxChars <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxChars)
        {
            return text;
        }

        return text[..SafeCutEnd(text, maxChars)];
    }

    /// <summary>Start index for a tail of <paramref name="length"/> chars without a leading lone surrogate.</summary>
    public static int SafeTailStart(string text, int length)
    {
        if (length <= 0)
        {
            return text.Length;
        }

        var start = Math.Max(0, text.Length - length);
        if (start < text.Length && char.IsLowSurrogate(text[start]))
        {
            start++;
        }

        if (start == text.Length - 1 && char.IsHighSurrogate(text[start]))
        {
            start++;
        }

        return start;
    }

    /// <summary>Substring that never starts on a trailing low surrogate or ends on a leading high surrogate.</summary>
    public static string SafeSlice(string text, int start, int length)
    {
        if (text.Length == 0 || length <= 0)
        {
            return string.Empty;
        }

        if (start < 0)
        {
            start = 0;
        }

        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1]))
        {
            start--;
        }

        if (start >= text.Length)
        {
            return string.Empty;
        }

        var end = Math.Min(text.Length, start + Math.Max(1, length));
        if (end < text.Length && end > start && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
        {
            end--;
        }

        return end <= start ? string.Empty : text[start..end];
    }
}
