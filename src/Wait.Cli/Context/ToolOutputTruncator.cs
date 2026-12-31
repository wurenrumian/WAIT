using System.Text;
using Wait.Cli.Config;

namespace Wait.Cli.Context;

/// <summary>Result of the L1 output gate: inline text (head/tail when spilled), overflow ref and token accounting.</summary>
public sealed record TruncatedOutput(
    string Text,
    string? Ref,
    bool Truncated,
    long OriginalBytes,
    long TokensBefore,
    long TokensAfter);

/// <summary>
/// L1 tool-output gate: clamps over-long lines, and spills outputs larger than <see cref="ToolOutputConfig.InlineMaxBytes"/>
/// to the append-only <see cref="OverflowStore"/> while inlining head + marker + tail.
/// </summary>
public sealed class ToolOutputTruncator
{
    private readonly int _maxLineChars;
    private readonly int _inlineMaxBytes;
    private readonly int _maxLines;
    private readonly int _headBytes;
    private readonly int _tailBytes;
    private readonly int _tailLines;
    private readonly OverflowStore _overflow;

    public ToolOutputTruncator(ToolOutputConfig options, OverflowStore overflow)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(overflow);

        _maxLineChars = options.MaxLineChars > 0 ? options.MaxLineChars : int.MaxValue;
        _inlineMaxBytes = Math.Max(0, options.InlineMaxBytes);
        _maxLines = options.MaxLines > 0 ? options.MaxLines : int.MaxValue;
        _headBytes = Math.Max(0, options.HeadBytes);
        _tailBytes = Math.Max(0, options.TailBytes);
        _tailLines = Math.Max(0, options.TailLines);
        _overflow = overflow;
    }

    public TruncatedOutput Truncate(string rawOutput)
    {
        if (string.IsNullOrEmpty(rawOutput))
        {
            return new TruncatedOutput(string.Empty, null, false, 0, 0, 0);
        }

        var tokensBefore = TokenEstimator.Estimate(rawOutput);

        // skill:// resource bodies are never truncated or spilled.
        if (rawOutput.StartsWith("<!-- skill:", StringComparison.Ordinal))
        {
            var skillBytes = Encoding.UTF8.GetByteCount(rawOutput);
            return new TruncatedOutput(rawOutput, null, false, skillBytes, tokensBefore, tokensBefore);
        }

        var bytes = Encoding.UTF8.GetBytes(rawOutput);
        var originalBytes = bytes.LongLength;
        var clamped = ClampLines(rawOutput, _maxLineChars);

        // Fits inline: only per-line clamping applies (byte and line ceilings).
        if (bytes.Length <= _inlineMaxBytes && CountLines(rawOutput) <= _maxLines)
        {
            return new TruncatedOutput(
                clamped,
                null,
                !ReferenceEquals(clamped, rawOutput),
                originalBytes,
                tokensBefore,
                TokenEstimator.Estimate(clamped));
        }

        // Too large: the full, untouched raw output goes to overflow storage.
        var overflowRef = _overflow.Write(rawOutput);

        var headEnd = ComputeHeadEnd(bytes, _headBytes);
        var tailStart = ComputeTailStart(bytes, _tailBytes, _tailLines);
        if (tailStart < headEnd)
        {
            tailStart = Math.Min(headEnd, bytes.Length);
            while (tailStart < bytes.Length && (bytes[tailStart] & 0xC0) == 0x80)
            {
                tailStart++;
            }
        }

        var headText = ClampLines(Encoding.UTF8.GetString(bytes, 0, headEnd), _maxLineChars);
        var tailText = ClampLines(Encoding.UTF8.GetString(bytes, tailStart, bytes.Length - tailStart), _maxLineChars);
        var omitted = Math.Max(0L, (long)bytes.Length - headEnd - (bytes.Length - tailStart));

        var marker =
            $"\n[... {omitted} bytes omitted; full output stored at {overflowRef} — use read with path \"{overflowRef}\" to retrieve ...]\n";
        var inline = string.Concat(headText, marker, tailText);

        return new TruncatedOutput(
            inline,
            overflowRef,
            true,
            originalBytes,
            tokensBefore,
            TokenEstimator.Estimate(inline));
    }

    private static int CountLines(string text)
    {
        var lines = 1;
        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                lines++;
            }
        }

        return lines;
    }

    private static int ComputeHeadEnd(byte[] bytes, int headBytes)
    {
        var end = Math.Min(headBytes, bytes.Length);
        if (end <= 0)
        {
            return 0;
        }

        // Back up to a UTF-8 character boundary (bytes[end] is the first excluded byte).
        while (end > 0 && end < bytes.Length && (bytes[end] & 0xC0) == 0x80)
        {
            end--;
        }

        // Prefer ending on a newline so the marker starts on a clean line.
        var lastNewline = Array.LastIndexOf(bytes, (byte)'\n', end - 1, end);
        if (lastNewline >= 0)
        {
            end = lastNewline + 1;
        }

        return end;
    }

    private static int ComputeTailStart(byte[] bytes, int tailBytes, int tailLines)
    {
        var len = bytes.Length;
        if (len == 0 || tailBytes <= 0 || tailLines <= 0)
        {
            return len;
        }

        var lower = Math.Max(0, len - tailBytes);
        var start = lower;

        // Trailing newline does not count as an extra empty line.
        var i = len - 1;
        if (bytes[i] == (byte)'\n')
        {
            i--;
        }

        var lines = 0;
        for (; i >= lower; i--)
        {
            if (bytes[i] != (byte)'\n')
            {
                continue;
            }

            lines++;
            start = i + 1;
            if (lines >= tailLines)
            {
                break;
            }
        }

        // Never cut in the middle of a multi-byte UTF-8 character.
        while (start < len && (bytes[start] & 0xC0) == 0x80)
        {
            start++;
        }

        return start;
    }

    private static string ClampLines(string text, int maxLineChars)
    {
        if (text.Length <= maxLineChars || !HasLongLine(text, maxLineChars))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        var lineStart = 0;
        while (lineStart <= text.Length)
        {
            var newline = text.IndexOf('\n', lineStart);
            var lineEnd = newline < 0 ? text.Length : newline;
            var lineLength = lineEnd - lineStart;

            if (lineLength > maxLineChars)
            {
                var take = Math.Max(0, maxLineChars - 1);
                if (take > 0 && char.IsHighSurrogate(text[lineStart + take - 1]))
                {
                    take--;
                }

                sb.Append(text, lineStart, take);
                sb.Append('…');
            }
            else
            {
                sb.Append(text, lineStart, lineLength);
            }

            if (newline < 0)
            {
                break;
            }

            sb.Append('\n');
            lineStart = newline + 1;
        }

        return sb.ToString();
    }

    private static bool HasLongLine(string text, int maxLineChars)
    {
        var lineStart = 0;
        while (lineStart < text.Length)
        {
            var newline = text.IndexOf('\n', lineStart);
            var lineEnd = newline < 0 ? text.Length : newline;
            if (lineEnd - lineStart > maxLineChars)
            {
                return true;
            }

            if (newline < 0)
            {
                break;
            }

            lineStart = newline + 1;
        }

        return false;
    }
}
