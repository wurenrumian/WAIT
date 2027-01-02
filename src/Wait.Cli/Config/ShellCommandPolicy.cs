using System.Text;

namespace Wait.Cli.Config;

/// <summary>
/// Shell-kind-agnostic splitter used by shell permission rules. Conservative by design: it splits
/// at unquoted control operators (semicolon, pipe, ampersand, newline, parentheses) and treats
/// command substitutions (<c>$(...)</c>, <c>@(...)</c>, <c>&lt;(...)</c>, <c>&gt;(...)</c>, backticks)
/// as separate commands so deny/ask rules also see what runs inside them. Input that cannot be
/// tokenized reliably is reported as <see cref="Parsed.Uncertain"/> (auto-allow is then downgraded to ask).
/// </summary>
internal static class ShellCommandPolicy
{
    private const int MaxDepth = 8;
    private const int MaxCandidates = 64;

    internal readonly record struct Parsed(
        IReadOnlyList<string> Candidates,
        bool HasControlSyntax,
        bool Uncertain);

    public static Parsed Parse(string command)
    {
        var builder = new Builder();
        Scan(command, depth: 0, builder);
        return new Parsed(builder.Candidates, builder.HasControlSyntax, builder.Uncertain);
    }

    /// <summary>
    /// Returns the segment with leading POSIX-style <c>NAME=value</c> assignments (including
    /// quoted values) or leading compound prefixes (<c>{ </c>, <c>! </c>) removed
    /// (<c>FOO=1 npm test</c> -&gt; <c>npm test</c>, <c>A='' rm -rf /</c> -&gt; <c>rm -rf /</c>),
    /// or null when nothing is stripped. Used only to detect deny/ask restrictions; it never
    /// widens an allow.
    /// </summary>
    public static string? StripLeadingAssignments(string segment)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return null;
        }

        var i = 0;
        var stripped = false;
        while (i < segment.Length)
        {
            while (i < segment.Length && char.IsWhiteSpace(segment[i]))
            {
                i++;
            }

            if (i >= segment.Length)
            {
                break;
            }

            // Strip leading compound-block / negation prefixes like "{ rm -rf /; }" or "! rm -rf /".
            if ((segment[i] is '{' or '!') &&
                (i + 1 < segment.Length && char.IsWhiteSpace(segment[i + 1])))
            {
                stripped = true;
                i++;
                continue;
            }

            var tokenStart = i;
            if (!TryConsumeAssignment(segment, ref i))
            {
                if (!stripped)
                {
                    return null;
                }

                var rest = segment[tokenStart..].Trim();
                return rest.Length > 0 ? rest : null;
            }

            stripped = true;
        }

        return null;
    }

    /// <summary>
    /// Quote-blind fallback splitter used ONLY when <see cref="Parsed.Uncertain"/> is true and
    /// ONLY to detect hard <c>deny</c> rules (never to widen <c>allow</c>). Splits on shell control
    /// operators regardless of quoting so backslash/backtick quote desynchronization cannot hide a
    /// denied command.
    /// </summary>
    public static IReadOnlyList<string> ExtractUncertainDenyFragments(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<string>();
        var start = 0;

        void AddSlice(int end)
        {
            if (results.Count >= MaxCandidates)
            {
                return;
            }

            var slice = command[start..end].Trim();
            if (slice.Length == 0)
            {
                return;
            }

            if (seen.Add(slice))
            {
                results.Add(slice);
            }

            // Also strip balanced or stray wrapping quotes / braces around the fragment.
            var trimmed = slice.Trim('"', '\'', '`', '{', '}', '(', ')').Trim();
            if (trimmed.Length > 0 && results.Count < MaxCandidates && seen.Add(trimmed))
            {
                results.Add(trimmed);
            }
        }

        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (c is ';' or '\n' or '\r' or '(' or ')' or '`' or '|' or '&')
            {
                AddSlice(i);
                if (c is '|' or '&' && i + 1 < command.Length && command[i + 1] == c)
                {
                    i++;
                }

                start = i + 1;
            }
        }

        AddSlice(command.Length);
        return results;
    }

    private static bool TryConsumeAssignment(string segment, ref int index)
    {
        var start = index;
        var eq = -1;
        for (var j = start; j < segment.Length; j++)
        {
            var c = segment[j];
            if (char.IsWhiteSpace(c))
            {
                break;
            }

            if (c == '=')
            {
                eq = j;
                break;
            }
        }

        if (eq <= start)
        {
            return false;
        }

        var name = segment.AsSpan(start, eq - start);
        if (!char.IsLetter(name[0]) && name[0] != '_')
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!char.IsLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        var i = eq + 1;
        var quote = '\0';
        while (i < segment.Length)
        {
            var c = segment[i];
            if (quote != '\0')
            {
                if (quote == '"' && c == '\\' && i + 1 < segment.Length)
                {
                    i += 2;
                    continue;
                }

                if (c == quote)
                {
                    quote = '\0';
                }

                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                break;
            }

            if (c is '"' or '\'')
            {
                quote = c;
                i++;
                continue;
            }

            if (c == '\\' && i + 1 < segment.Length)
            {
                i += 2;
                continue;
            }

            if (c is '`' or '$' or '(' or ')')
            {
                return false;
            }

            i++;
        }

        if (quote != '\0')
        {
            return false;
        }

        index = i;
        return true;
    }

    private static bool TrySubstitutionStart(string text, int index, out int openParen)
    {
        openParen = -1;
        if (index + 1 >= text.Length || text[index + 1] != '(')
        {
            return false;
        }

        if (text[index] is not ('$' or '@' or '<' or '>'))
        {
            return false;
        }

        openParen = index + 1;
        return true;
    }

    private static int FindClosingParen(string text, int openIndex)
    {
        var depth = 0;
        var quote = '\0';
        for (var i = openIndex; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static void Scan(string text, int depth, Builder builder)
    {
        if (depth > MaxDepth)
        {
            builder.Uncertain = true;
            return;
        }

        var segment = new StringBuilder();
        var quote = '\0';

        void Flush()
        {
            if (segment.Length == 0)
            {
                return;
            }

            builder.Add(segment.ToString());
            segment.Clear();
        }

        void Boundary()
        {
            builder.HasControlSyntax = true;
            Flush();
        }

        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];

            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                    segment.Append(c);
                    i++;
                    continue;
                }

                if (quote == '"')
                {
                    if (c == '`')
                    {
                        // Backtick substitution (POSIX) vs PowerShell escape: opaque either way.
                        builder.HasControlSyntax = true;
                        var close = text.IndexOf('`', i + 1);
                        segment.Append(' ');
                        if (close < 0)
                        {
                            builder.Uncertain = true;
                            i++;
                            continue;
                        }

                        Scan(text[(i + 1)..close], depth + 1, builder);
                        i = close + 1;
                        continue;
                    }

                    if (c == '$' && i + 1 < text.Length && text[i + 1] == '(')
                    {
                        builder.HasControlSyntax = true;
                        var close = FindClosingParen(text, i + 1);
                        segment.Append(' ');
                        if (close < 0)
                        {
                            builder.Uncertain = true;
                            Scan(text[(i + 2)..], depth + 1, builder);
                            i = text.Length;
                            continue;
                        }

                        Scan(text[(i + 2)..close], depth + 1, builder);
                        i = close + 1;
                        continue;
                    }
                }

                segment.Append(c);
                i++;
                continue;
            }

            switch (c)
            {
                case '\\':
                    if (i + 1 < text.Length)
                    {
                        var next = text[i + 1];
                        if (next == '\\')
                        {
                            segment.Append("\\\\");
                            i += 2;
                            continue;
                        }

                        if (next is '"' or '\'')
                        {
                            // In POSIX shells, \" or \' is a literal quote that does NOT start a
                            // quoted span; treat it as literal and mark Uncertain so auto-allow
                            // never trusts shell-dependent escaping while subsequent control
                            // operators (e.g. "; rm -rf /") are still split as candidates.
                            builder.Uncertain = true;
                            segment.Append('\\');
                            segment.Append(next);
                            i += 2;
                            continue;
                        }
                    }

                    segment.Append(c);
                    i++;
                    continue;
                case '\'':
                case '"':
                    quote = c;
                    segment.Append(c);
                    i++;
                    continue;
                case '`':
                {
                    builder.HasControlSyntax = true;
                    var close = text.IndexOf('`', i + 1);
                    if (close < 0)
                    {
                        builder.Uncertain = true;
                        segment.Append(text, i, text.Length - i);
                        i = text.Length;
                        continue;
                    }

                    segment.Append(' ');
                    Scan(text[(i + 1)..close], depth + 1, builder);
                    i = close + 1;
                    continue;
                }
                case '\n':
                case '\r':
                case ';':
                case '(':
                case ')':
                    Boundary();
                    i++;
                    continue;
                case '&':
                    if (i + 1 < text.Length && text[i + 1] == '&')
                    {
                        Boundary();
                        i += 2;
                        continue;
                    }

                    if (i + 1 < text.Length && text[i + 1] == '>')
                    {
                        segment.Append("&>");
                        i += 2;
                        continue;
                    }

                    if (i > 0 && (text[i - 1] == '>' || text[i - 1] == '<'))
                    {
                        // File-descriptor duplication / redirection: 2>&1, <&0.
                        segment.Append(c);
                        i++;
                        continue;
                    }

                    Boundary();
                    i++;
                    continue;
                case '|':
                    if (i + 1 < text.Length && text[i + 1] == '|')
                    {
                        Boundary();
                        i += 2;
                        continue;
                    }

                    if (i > 0 && text[i - 1] == '>')
                    {
                        // noclobber redirection >|.
                        segment.Append(c);
                        i++;
                        continue;
                    }

                    Boundary();
                    i += i + 1 < text.Length && text[i + 1] == '&' ? 2 : 1;
                    continue;
                default:
                    if (TrySubstitutionStart(text, i, out var openParen))
                    {
                        builder.HasControlSyntax = true;
                        var close = FindClosingParen(text, openParen);
                        segment.Append(' ');
                        if (close < 0)
                        {
                            builder.Uncertain = true;
                            Scan(text[(openParen + 1)..], depth + 1, builder);
                            i = text.Length;
                            continue;
                        }

                        Scan(text[(openParen + 1)..close], depth + 1, builder);
                        i = close + 1;
                        continue;
                    }

                    segment.Append(c);
                    i++;
                    continue;
            }
        }

        if (quote != '\0')
        {
            builder.Uncertain = true;
        }

        Flush();
    }

    private sealed class Builder
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

        public List<string> Candidates { get; } = [];

        public bool HasControlSyntax { get; set; }

        public bool Uncertain { get; set; }

        public void Add(string candidate)
        {
            var trimmed = candidate.Trim();
            if (trimmed.Length == 0)
            {
                return;
            }

            if (Candidates.Count >= MaxCandidates)
            {
                Uncertain = true;
                return;
            }

            if (_seen.Add(trimmed))
            {
                Candidates.Add(trimmed);
            }
        }
    }
}
