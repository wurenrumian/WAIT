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

    internal readonly record struct RestrictionVariant(string Command, bool IsControlPrefix);

    /// <summary>
    /// Returns the segment with leading POSIX-style <c>NAME=value</c> assignments (including
    /// quoted values and variable expansions) or leading compound prefixes (<c>{ </c>, <c>! </c>)
    /// removed, or null when nothing is stripped. Used only to detect deny/ask restrictions; it
    /// never widens an allow.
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
    /// Expands normalized restriction-check variants for one shell segment: shell-unquoted form,
    /// leading control keywords (<c>if</c>/<c>then</c>/<c>do</c>/...), leading <c>NAME=value</c>
    /// assignments, command wrappers (<c>command</c>/<c>exec</c>/<c>env</c>/<c>sudo</c>/...), and
    /// executable path basename (<c>/bin/rm</c> -&gt; <c>rm</c>). Used only to tighten deny/ask
    /// checks; never widens an allow.
    /// </summary>
    public static IReadOnlyList<RestrictionVariant> ExpandRestrictionVariants(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return [];
        }

        const int maxVariants = 24;
        var original = segment.Trim();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal) { [original] = -1 };
        var results = new List<RestrictionVariant>();
        var queue = new Queue<(string Text, bool IsControl)>();
        queue.Enqueue((original, false));

        void Enqueue(string? candidate, bool isControl)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            var trimmed = candidate.Trim();
            if (trimmed.Length == 0)
            {
                return;
            }

            if (seen.TryGetValue(trimmed, out var existingIndex))
            {
                if (isControl && existingIndex >= 0 && !results[existingIndex].IsControlPrefix)
                {
                    results[existingIndex] = new RestrictionVariant(trimmed, true);
                }

                return;
            }

            if (results.Count >= maxVariants)
            {
                return;
            }

            seen[trimmed] = results.Count;
            results.Add(new RestrictionVariant(trimmed, isControl));
            queue.Enqueue((trimmed, isControl));
        }

        while (queue.Count > 0 && results.Count < maxVariants)
        {
            var (current, inheritedControl) = queue.Dequeue();

            var unquoted = Unquote(current);
            if (unquoted is not null)
            {
                Enqueue(unquoted, inheritedControl);
            }

            var strippedAssign = StripLeadingAssignments(current);
            if (strippedAssign is not null)
            {
                var startedWithControl = current.Length >= 2 &&
                                         (current[0] is '{' or '!') &&
                                         char.IsWhiteSpace(current[1]);
                Enqueue(strippedAssign, inheritedControl || startedWithControl);
            }

            if (TryStripLeadingControlKeyword(current, out var afterKeyword))
            {
                Enqueue(afterKeyword, true);
            }

            if (TryStripWrapper(current, out var afterWrapper))
            {
                Enqueue(afterWrapper, inheritedControl);
            }

            if (TryStripExecutablePath(current, out var afterPath))
            {
                Enqueue(afterPath, inheritedControl);
            }
        }

        return results;
    }

    /// <summary>
    /// Removes POSIX quoting and backslash escapes from a shell segment so obfuscated commands
    /// such as <c>"rm" -rf /</c>, <c>r''m -rf /</c>, or <c>\rm -rf /</c> still match rules.
    /// Returns null when the segment is unchanged.
    /// </summary>
    public static string? Unquote(string segment)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return null;
        }

        var changed = false;
        var sb = new StringBuilder(segment.Length);
        var quote = '\0';
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (quote != '\0')
            {
                if (quote == '"' && c == '\\' && i + 1 < segment.Length &&
                    segment[i + 1] is '"' or '\\' or '$' or '`')
                {
                    sb.Append(segment[i + 1]);
                    i++;
                    changed = true;
                    continue;
                }

                if (c == quote)
                {
                    quote = '\0';
                    changed = true;
                    continue;
                }

                sb.Append(c);
                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                changed = true;
                continue;
            }

            if (c == '\\' && i + 1 < segment.Length)
            {
                sb.Append(segment[i + 1]);
                i++;
                changed = true;
                continue;
            }

            sb.Append(c);
        }

        if (!changed)
        {
            return null;
        }

        var result = sb.ToString().Trim();
        return result.Length > 0 && !string.Equals(result, segment.Trim(), StringComparison.Ordinal)
            ? result
            : null;
    }

    private static bool TryStripLeadingControlKeyword(string segment, out string rest)
    {
        rest = string.Empty;
        if (!TryReadShellWord(segment, 0, out var word, out var next))
        {
            return false;
        }

        var isKeyword = word.Equals("if", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("then", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("elif", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("else", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("do", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("while", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("until", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("time", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("coproc", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("nocorrect", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("noglob", StringComparison.OrdinalIgnoreCase);
        if (!isKeyword)
        {
            return false;
        }

        var trimmed = segment[next..].Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        rest = trimmed;
        return true;
    }

    private static bool TryStripWrapper(string segment, out string rest)
    {
        rest = string.Empty;
        if (!TryReadShellWord(segment, 0, out var rawFirst, out var pos))
        {
            return false;
        }

        var first = ExtractBasename(UnquoteWord(rawFirst));
        if (first.Length == 0)
        {
            return false;
        }

        if (first.Equals("command", StringComparison.OrdinalIgnoreCase))
        {
            return SkipWrapperArgs(segment, pos, allowAssignments: false, takesArgFlags: [], out rest);
        }

        if (first.Equals("exec", StringComparison.OrdinalIgnoreCase))
        {
            return SkipWrapperArgs(segment, pos, allowAssignments: false, takesArgFlags: ["-a"], out rest);
        }

        if (first.Equals("env", StringComparison.OrdinalIgnoreCase))
        {
            return SkipWrapperArgs(segment, pos, allowAssignments: true, takesArgFlags: ["-u", "-C", "-S", "--unset", "--chdir"], out rest);
        }

        if (first.Equals("sudo", StringComparison.OrdinalIgnoreCase))
        {
            return SkipWrapperArgs(segment, pos, allowAssignments: true, takesArgFlags: ["-u", "-g", "-C", "-D", "-h", "-p", "-r", "-t", "-U"], out rest);
        }

        if (first.Equals("nice", StringComparison.OrdinalIgnoreCase))
        {
            return SkipWrapperArgs(segment, pos, allowAssignments: false, takesArgFlags: ["-n", "--adjustment"], out rest);
        }

        if (first.Equals("nohup", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("builtin", StringComparison.OrdinalIgnoreCase))
        {
            return SkipWrapperArgs(segment, pos, allowAssignments: false, takesArgFlags: [], out rest);
        }

        return false;
    }

    private static bool SkipWrapperArgs(
        string segment,
        int pos,
        bool allowAssignments,
        string[] takesArgFlags,
        out string rest)
    {
        rest = string.Empty;
        var i = pos;
        var endOfOptions = false;
        while (i < segment.Length)
        {
            while (i < segment.Length && char.IsWhiteSpace(segment[i]))
            {
                i++;
            }

            if (i >= segment.Length)
            {
                return false;
            }

            if (allowAssignments)
            {
                var assignPos = i;
                if (TryConsumeAssignment(segment, ref assignPos))
                {
                    i = assignPos;
                    continue;
                }
            }

            if (!endOfOptions && TryReadShellWord(segment, i, out var token, out var next))
            {
                var unquoted = UnquoteWord(token);
                if (unquoted == "--")
                {
                    endOfOptions = true;
                    i = next;
                    continue;
                }

                if (unquoted.Length > 1 && unquoted[0] == '-')
                {
                    i = next;
                    foreach (var flag in takesArgFlags)
                    {
                        if (string.Equals(unquoted, flag, StringComparison.Ordinal))
                        {
                            if (TryReadShellWord(segment, i, out _, out var afterArg))
                            {
                                i = afterArg;
                            }

                            break;
                        }
                    }

                    continue;
                }
            }

            var remaining = segment[i..].Trim();
            if (remaining.Length == 0)
            {
                return false;
            }

            rest = remaining;
            return true;
        }

        return false;
    }

    private static bool TryStripExecutablePath(string segment, out string rest)
    {
        rest = string.Empty;
        if (!TryReadShellWord(segment, 0, out var first, out var next))
        {
            return false;
        }

        var unquoted = UnquoteWord(first);
        var basename = ExtractBasename(unquoted);
        if (basename.Length == 0 || string.Equals(basename, unquoted, StringComparison.Ordinal))
        {
            return false;
        }

        var tail = segment[next..];
        rest = (basename + tail).Trim();
        return rest.Length > 0;
    }

    private static bool TryReadShellWord(string text, int start, out string word, out int nextIndex)
    {
        word = string.Empty;
        nextIndex = start;
        var i = start;
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        if (i >= text.Length)
        {
            return false;
        }

        var wordStart = i;
        var quote = '\0';
        while (i < text.Length)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (quote == '"' && c == '\\' && i + 1 < text.Length &&
                    text[i + 1] is '"' or '\\' or '$' or '`')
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

            if (c is '\'' or '"')
            {
                quote = c;
                i++;
                continue;
            }

            if (c == '\\' && i + 1 < text.Length)
            {
                i += 2;
                continue;
            }

            i++;
        }

        word = text[wordStart..i];
        nextIndex = i;
        return word.Length > 0;
    }

    private static string UnquoteWord(string word) => Unquote(word) ?? word;

    private static string ExtractBasename(string token)
    {
        var lastSlash = token.LastIndexOfAny(['/', '\\']);
        if (lastSlash < 0)
        {
            return token;
        }

        var name = token[(lastSlash + 1)..];
        return name is "" or "." or ".." ? string.Empty : name;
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

            if (c == '$')
            {
                if (!TryConsumeVariableExpansion(segment, ref i))
                {
                    return false;
                }

                continue;
            }

            if (c is '`' or '(' or ')')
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

    private static bool TryConsumeVariableExpansion(string segment, ref int index)
    {
        var i = index;
        if (i + 1 >= segment.Length)
        {
            return false;
        }

        var next = segment[i + 1];
        if (next == '(')
        {
            // Command substitution $(...) is not a plain variable expansion.
            return false;
        }

        if (next == '{')
        {
            var j = i + 2;
            while (j < segment.Length && segment[j] != '}')
            {
                if (segment[j] == '`' || (segment[j] == '$' && j + 1 < segment.Length && segment[j + 1] == '('))
                {
                    return false;
                }

                j++;
            }

            if (j >= segment.Length)
            {
                return false;
            }

            index = j + 1;
            return true;
        }

        if (char.IsLetter(next) || next == '_')
        {
            var j = i + 2;
            while (j < segment.Length && (char.IsLetterOrDigit(segment[j]) || segment[j] == '_'))
            {
                j++;
            }

            index = j;
            return true;
        }

        if (char.IsDigit(next) || next is '?' or '!' or '$' or '#' or '@' or '*' or '-')
        {
            index = i + 2;
            return true;
        }

        return false;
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
                if (quote == '"' && c == '\\' && i + 1 < text.Length &&
                    text[i + 1] is '"' or '\\' or '$' or '`')
                {
                    i++;
                    continue;
                }

                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c == '\\' && i + 1 < text.Length)
            {
                i++;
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
                    if (c == '\\' && i + 1 < text.Length &&
                        text[i + 1] is '"' or '\\' or '$' or '`')
                    {
                        var next = text[i + 1];
                        if (next == '"')
                        {
                            // POSIX treats \" inside double quotes as an escaped literal quote,
                            // while PowerShell/cmd do not. Consume both characters so POSIX
                            // segments after the closing quote are still split, and mark Uncertain
                            // so quote-blind deny extraction and ask downgrade also protect
                            // PowerShell/cmd interpretations.
                            builder.Uncertain = true;
                        }

                        segment.Append('\\');
                        segment.Append(next);
                        i += 2;
                        continue;
                    }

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
