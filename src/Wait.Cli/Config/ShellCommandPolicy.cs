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
    /// Returns the segment with leading POSIX-style <c>NAME=value</c> assignments removed
    /// (<c>FOO=1 npm test</c> -&gt; <c>npm test</c>), or null when nothing is stripped. Used only to
    /// detect deny/ask restrictions; it never widens an allow. Quoted or non-literal assignment
    /// values are left untouched.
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
            var tokenStart = i;
            while (i < segment.Length && !char.IsWhiteSpace(segment[i]))
            {
                i++;
            }

            if (!IsAssignment(segment.AsSpan(tokenStart, i - tokenStart)))
            {
                if (!stripped)
                {
                    return null;
                }

                var rest = segment[tokenStart..].Trim();
                return rest.Length > 0 ? rest : null;
            }

            stripped = true;
            while (i < segment.Length && char.IsWhiteSpace(segment[i]))
            {
                i++;
            }
        }

        return null;
    }

    private static bool IsAssignment(ReadOnlySpan<char> token)
    {
        var eq = token.IndexOf('=');
        if (eq <= 0)
        {
            return false;
        }

        var name = token[..eq];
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

        foreach (var c in token[(eq + 1)..])
        {
            if (c is '"' or '\'' or '`' or '$' or '(' or ')')
            {
                return false;
            }
        }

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
