using System.Net;
using System.Text;

namespace Wait.Cli.Tools.Builtin;

internal static partial class WebTools
{
    private const int MaxHtmlFrameDepth = 64;

    /// <summary>Convert HTML to readable markdown (default) or plain text.</summary>
    public static string HtmlToText(string html, bool markdown) =>
        ConvertHtmlToText(html, markdown, CancellationToken.None);

    /// <summary>Convert HTML to readable markdown (default) or plain text with cooperative cancellation.</summary>
    internal static string ConvertHtmlToText(string html, bool markdown, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(html))
        {
            return string.Empty;
        }

        var output = new StringBuilder(html.Length);
        var frames = new Stack<HtmlFrame>();
        var i = 0;
        var length = html.Length;
        var iterations = 0;

        StringBuilder Current() => frames.Count > 0 ? frames.Peek().Builder : output;

        while (i < length)
        {
            if ((++iterations & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (html[i] != '<')
            {
                var next = html.IndexOf('<', i);
                if (next < 0)
                {
                    next = length;
                }

                AppendDecodedText(Current(), html.AsSpan(i, next - i));
                i = next;
                continue;
            }

            if (html.AsSpan(i).StartsWith("<!--", StringComparison.Ordinal))
            {
                var end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? length : end + 3;
                continue;
            }

            if (i + 1 < length && (html[i + 1] == '!' || html[i + 1] == '?'))
            {
                var end = html.IndexOf('>', i + 2);
                i = end < 0 ? length : end + 1;
                continue;
            }

            var p = i + 1;
            var closing = false;
            if (p < length && html[p] == '/')
            {
                closing = true;
                p++;
            }

            var nameStart = p;
            while (p < length && IsTagNameChar(html[p]))
            {
                p++;
            }

            if (p == nameStart)
            {
                AppendDecodedText(Current(), html.AsSpan(i, 1));
                i++;
                continue;
            }

            var name = html.AsSpan(nameStart, p - nameStart);
            var attrStart = p;
            if (!TryScanTagEnd(html, p, out var tagEnd))
            {
                // Unclosed tag: no '>' remains, keep the remainder as literal text.
                AppendDecodedText(Current(), html.AsSpan(i));
                i = length;
                break;
            }

            var attrs = html.AsSpan(attrStart, tagEnd - attrStart);
            i = tagEnd + 1;

            if (closing)
            {
                HandleClosingTag(name, markdown, output, frames);
                continue;
            }

            var selfClosing = IsSelfClosing(attrs);

            if (IsTag(name, "script") || IsTag(name, "style") || IsTag(name, "noscript") ||
                IsTag(name, "svg") || IsTag(name, "template"))
            {
                if (!selfClosing)
                {
                    SkipElement(html, ref i, name, ct);
                }

                continue;
            }

            if (IsTag(name, "pre"))
            {
                if (!selfClosing)
                {
                    HandlePre(html, ref i, markdown, Current(), ct);
                }

                continue;
            }

            if (IsTag(name, "br"))
            {
                Current().Append('\n');
                continue;
            }

            if (IsTag(name, "hr"))
            {
                if (markdown)
                {
                    Current().Append("\n\n---\n\n");
                }

                continue;
            }

            if (IsTag(name, "img"))
            {
                if (markdown)
                {
                    var src = ExtractAttribute(attrs, "src");
                    var alt = ExtractAttribute(attrs, "alt");
                    if (src.Length == 0)
                    {
                        Current().Append(alt);
                    }
                    else
                    {
                        Current().Append("![").Append(alt).Append("](").Append(src).Append(')');
                    }
                }

                continue;
            }

            if (selfClosing)
            {
                continue;
            }

            if (IsTag(name, "li"))
            {
                if (frames.Count < MaxHtmlFrameDepth)
                {
                    frames.Push(new HtmlFrame(HtmlFrameKind.ListItem));
                }

                continue;
            }

            if (!markdown)
            {
                continue;
            }

            if (IsTag(name, "a"))
            {
                if (frames.Count < MaxHtmlFrameDepth)
                {
                    var href = ExtractAttribute(attrs, "href").Trim();
                    frames.Push(new HtmlFrame(HtmlFrameKind.Link) { Argument = href });
                }

                continue;
            }

            if (IsTag(name, "strong") || IsTag(name, "b"))
            {
                if (frames.Count < MaxHtmlFrameDepth && AllowsFormatting(frames))
                {
                    frames.Push(new HtmlFrame(HtmlFrameKind.Bold));
                }

                continue;
            }

            if (IsTag(name, "em") || IsTag(name, "i"))
            {
                if (frames.Count < MaxHtmlFrameDepth && AllowsFormatting(frames))
                {
                    frames.Push(new HtmlFrame(HtmlFrameKind.Italic));
                }

                continue;
            }

            if (IsTag(name, "code"))
            {
                if (frames.Count < MaxHtmlFrameDepth && AllowsFormatting(frames))
                {
                    frames.Push(new HtmlFrame(HtmlFrameKind.Code));
                }

                continue;
            }

            if (name.Length == 2 && (name[0] == 'h' || name[0] == 'H') && name[1] >= '1' && name[1] <= '6' &&
                frames.Count < MaxHtmlFrameDepth &&
                (AllowsFormatting(frames) || frames.Count == 0) &&
                !IsInsideInlineOrList(frames))
            {
                frames.Push(new HtmlFrame(HtmlFrameKind.Heading) { Level = name[1] - '0' });
            }
        }

        // Unclosed formatting frames degrade to their inner text (like a non-matching regex pair).
        while (frames.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var frame = frames.Pop();
            AppendPlainFrame(Current(), frame);
        }

        return NormalizeOutput(output.ToString());
    }

    private enum HtmlFrameKind
    {
        Bold,
        Italic,
        Code,
        Link,
        Heading,
        ListItem,
    }

    private sealed class HtmlFrame
    {
        public HtmlFrame(HtmlFrameKind kind)
        {
            Kind = kind;
        }

        public HtmlFrameKind Kind { get; }

        public StringBuilder Builder { get; } = new();

        public string Argument { get; init; } = string.Empty;

        public int Level { get; init; }
    }

    private static bool AllowsFormatting(Stack<HtmlFrame> frames)
    {
        if (frames.Count == 0)
        {
            return true;
        }

        return frames.Peek().Kind is HtmlFrameKind.Bold or HtmlFrameKind.Italic or HtmlFrameKind.Code;
    }

    private static bool IsInsideInlineOrList(Stack<HtmlFrame> frames)
    {
        if (frames.Count == 0)
        {
            return false;
        }

        return frames.Peek().Kind is HtmlFrameKind.Link or HtmlFrameKind.ListItem or HtmlFrameKind.Heading;
    }

    private static void HandleClosingTag(ReadOnlySpan<char> name, bool markdown, StringBuilder output, Stack<HtmlFrame> frames)
    {
        if (IsTag(name, "li"))
        {
            if (frames.Count > 0 && frames.Peek().Kind == HtmlFrameKind.ListItem)
            {
                var frame = frames.Pop();
                CurrentFor(output, frames).Append("\n- ").Append(frame.Builder.ToString().Trim());
            }

            return;
        }

        if (IsTag(name, "pre"))
        {
            return;
        }

        if (IsTag(name, "a"))
        {
            if (markdown && frames.Count > 0 && frames.Peek().Kind == HtmlFrameKind.Link)
            {
                var frame = frames.Pop();
                var parent = CurrentFor(output, frames);
                var inner = frame.Builder.ToString();
                if (frame.Argument.Length == 0)
                {
                    parent.Append(inner);
                }
                else
                {
                    var label = inner.Trim();
                    if (label.Length == 0)
                    {
                        label = frame.Argument;
                    }

                    parent.Append('[').Append(label).Append("](").Append(frame.Argument).Append(')');
                }
            }

            return;
        }

        if (IsTag(name, "strong") || IsTag(name, "b"))
        {
            CloseFormatting(HtmlFrameKind.Bold, "**", "**", output, frames);
            return;
        }

        if (IsTag(name, "em") || IsTag(name, "i"))
        {
            CloseFormatting(HtmlFrameKind.Italic, "*", "*", output, frames);
            return;
        }

        if (IsTag(name, "code"))
        {
            CloseFormatting(HtmlFrameKind.Code, "`", "`", output, frames);
            return;
        }

        if (name.Length == 2 && (name[0] == 'h' || name[0] == 'H') && name[1] >= '1' && name[1] <= '6')
        {
            if (markdown && frames.Count > 0 &&
                frames.Peek().Kind == HtmlFrameKind.Heading &&
                frames.Peek().Level == name[1] - '0')
            {
                var frame = frames.Pop();
                var inner = frame.Builder.ToString().Trim();
                CurrentFor(output, frames)
                    .Append("\n\n")
                    .Append('#', frame.Level)
                    .Append(' ')
                    .Append(inner)
                    .Append("\n\n");
            }

            return;
        }

        if (IsBlockEndTag(name))
        {
            CurrentFor(output, frames).Append("\n\n");
        }
    }

    private static void CloseFormatting(
        HtmlFrameKind kind,
        string open,
        string close,
        StringBuilder output,
        Stack<HtmlFrame> frames)
    {
        if (frames.Count > 0 && frames.Peek().Kind == kind)
        {
            var frame = frames.Pop();
            var parent = CurrentFor(output, frames);
            parent.Append(open).Append(frame.Builder.ToString().Trim()).Append(close);
        }
    }

    private static void AppendPlainFrame(StringBuilder parent, HtmlFrame frame)
    {
        var inner = frame.Builder.ToString();
        switch (frame.Kind)
        {
            case HtmlFrameKind.Link when frame.Argument.Length > 0:
                var label = inner.Trim();
                if (label.Length == 0)
                {
                    label = frame.Argument;
                }

                parent.Append('[').Append(label).Append("](").Append(frame.Argument).Append(')');
                break;
            case HtmlFrameKind.ListItem:
                parent.Append("\n- ").Append(inner.Trim());
                break;
            case HtmlFrameKind.Heading:
                parent.Append("\n\n").Append('#', frame.Level).Append(' ').Append(inner.Trim()).Append("\n\n");
                break;
            case HtmlFrameKind.Bold:
                parent.Append("**").Append(inner.Trim()).Append("**");
                break;
            case HtmlFrameKind.Italic:
                parent.Append('*').Append(inner.Trim()).Append('*');
                break;
            case HtmlFrameKind.Code:
                parent.Append('`').Append(inner.Trim()).Append('`');
                break;
            default:
                parent.Append(inner);
                break;
        }
    }

    private static StringBuilder CurrentFor(StringBuilder output, Stack<HtmlFrame> frames) =>
        frames.Count > 0 ? frames.Peek().Builder : output;

    private static bool IsBlockEndTag(ReadOnlySpan<char> name) =>
        IsTag(name, "p") || IsTag(name, "div") || IsTag(name, "section") || IsTag(name, "article") ||
        IsTag(name, "tr") || IsTag(name, "table") || IsTag(name, "ul") || IsTag(name, "ol") ||
        IsTag(name, "header") || IsTag(name, "footer") || IsTag(name, "main") || IsTag(name, "aside") ||
        IsTag(name, "nav") || IsTag(name, "blockquote");

    private static bool IsTag(ReadOnlySpan<char> name, string tag) =>
        name.Equals(tag, StringComparison.OrdinalIgnoreCase);

    private static bool IsTagNameChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_';

    private static bool TryScanTagEnd(string html, int start, out int end)
    {
        var quote = '\0';
        for (var i = start; i < html.Length; i++)
        {
            var c = html[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c == '"' || c == '\'')
            {
                quote = c;
                continue;
            }

            if (c == '>')
            {
                end = i;
                return true;
            }
        }

        end = -1;
        return false;
    }

    private static bool IsSelfClosing(ReadOnlySpan<char> attrs)
    {
        var trimmed = attrs.TrimEnd();
        return trimmed.Length > 0 && trimmed[^1] == '/';
    }

    private static void SkipElement(string html, ref int i, ReadOnlySpan<char> name, CancellationToken ct)
    {
        var length = html.Length;
        var iterations = 0;
        while (i < length)
        {
            if ((++iterations & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var lt = html.IndexOf('<', i);
            if (lt < 0)
            {
                i = length;
                return;
            }

            if (lt + 2 + name.Length < length &&
                html[lt + 1] == '/' &&
                html.AsSpan(lt + 2, name.Length).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                var boundary = lt + 2 + name.Length;
                if (html[boundary] == '>' || char.IsWhiteSpace(html[boundary]) || html[boundary] == '/')
                {
                    var gt = html.IndexOf('>', boundary);
                    i = gt < 0 ? length : gt + 1;
                    return;
                }
            }

            i = lt + 1;
        }
    }

    private static void HandlePre(string html, ref int i, bool markdown, StringBuilder target, CancellationToken ct)
    {
        var content = new StringBuilder();
        var closed = CapturePreContent(html, ref i, content, ct);
        var code = content.ToString();
        if (!closed)
        {
            target.Append(code);
            return;
        }

        if (markdown)
        {
            target.Append("\n\n```\n").Append(code.Trim('\n')).Append("\n```\n\n");
        }
        else
        {
            target.Append("\n\n").Append(code.Trim()).Append("\n\n");
        }
    }

    private static bool CapturePreContent(string html, ref int i, StringBuilder sb, CancellationToken ct)
    {
        var length = html.Length;
        var iterations = 0;
        while (i < length)
        {
            if ((++iterations & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (html[i] != '<')
            {
                var next = html.IndexOf('<', i);
                if (next < 0)
                {
                    next = length;
                }

                AppendDecodedText(sb, html.AsSpan(i, next - i));
                i = next;
                continue;
            }

            if (html.AsSpan(i).StartsWith("<!--", StringComparison.Ordinal))
            {
                var end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? length : end + 3;
                continue;
            }

            if (i + 1 < length && (html[i + 1] == '!' || html[i + 1] == '?'))
            {
                var end = html.IndexOf('>', i + 2);
                i = end < 0 ? length : end + 1;
                continue;
            }

            var p = i + 1;
            var closing = false;
            if (p < length && html[p] == '/')
            {
                closing = true;
                p++;
            }

            var nameStart = p;
            while (p < length && IsTagNameChar(html[p]))
            {
                p++;
            }

            if (p == nameStart)
            {
                AppendDecodedText(sb, html.AsSpan(i, 1));
                i++;
                continue;
            }

            var name = html.AsSpan(nameStart, p - nameStart);
            var attrStart = p;
            if (!TryScanTagEnd(html, p, out var tagEnd))
            {
                AppendDecodedText(sb, html.AsSpan(i));
                i = length;
                return false;
            }

            var attrs = html.AsSpan(attrStart, tagEnd - attrStart);
            i = tagEnd + 1;
            if (closing)
            {
                if (IsTag(name, "pre"))
                {
                    return true;
                }

                continue;
            }

            if (!IsSelfClosing(attrs) &&
                (IsTag(name, "script") || IsTag(name, "style") || IsTag(name, "noscript") ||
                 IsTag(name, "svg") || IsTag(name, "template")))
            {
                SkipElement(html, ref i, name, ct);
            }
        }

        return false;
    }

    private static void AppendDecodedText(StringBuilder sb, ReadOnlySpan<char> text)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (text.Contains('&'))
        {
            AppendNormalized(sb, WebUtility.HtmlDecode(text.ToString()).AsSpan());
        }
        else
        {
            AppendNormalized(sb, text);
        }
    }

    private static void AppendNormalized(StringBuilder sb, ReadOnlySpan<char> text)
    {
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r' || c == '\u00a0')
            {
                if (i > start)
                {
                    sb.Append(text[start..i]);
                }

                if (c == '\r')
                {
                    sb.Append('\n');
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }
                }
                else
                {
                    sb.Append(' ');
                }

                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            sb.Append(text[start..]);
        }
    }

    private static string ExtractAttribute(ReadOnlySpan<char> attrs, string name)
    {
        var i = 0;
        while (i < attrs.Length)
        {
            while (i < attrs.Length && (char.IsWhiteSpace(attrs[i]) || attrs[i] == '/' || attrs[i] == '>'))
            {
                i++;
            }

            var nameStart = i;
            while (i < attrs.Length && !char.IsWhiteSpace(attrs[i]) && attrs[i] != '=' && attrs[i] != '/' && attrs[i] != '>')
            {
                i++;
            }

            if (i == nameStart)
            {
                i++;
                continue;
            }

            var attrName = attrs[nameStart..i];
            while (i < attrs.Length && char.IsWhiteSpace(attrs[i]))
            {
                i++;
            }

            if (i >= attrs.Length || attrs[i] != '=')
            {
                continue;
            }

            i++;
            while (i < attrs.Length && char.IsWhiteSpace(attrs[i]))
            {
                i++;
            }

            if (i >= attrs.Length)
            {
                break;
            }

            ReadOnlySpan<char> value;
            if (attrs[i] == '"' || attrs[i] == '\'')
            {
                var quote = attrs[i];
                i++;
                var valueStart = i;
                while (i < attrs.Length && attrs[i] != quote)
                {
                    i++;
                }

                value = attrs[valueStart..i];
                if (i < attrs.Length)
                {
                    i++;
                }
            }
            else
            {
                var valueStart = i;
                while (i < attrs.Length && !char.IsWhiteSpace(attrs[i]) && attrs[i] != '>' && attrs[i] != '/')
                {
                    i++;
                }

                value = attrs[valueStart..i];
            }

            if (!attrName.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = value.ToString();
            if (text.Contains('&'))
            {
                text = WebUtility.HtmlDecode(text);
            }

            return text.Replace("\r\n", " ", StringComparison.Ordinal)
                .Replace('\r', ' ')
                .Replace('\u00a0', ' ');
        }

        return string.Empty;
    }

    private static string NormalizeOutput(string text)
    {
        var sb = new StringBuilder(text.Length);
        var blankRun = 0;
        var lineStart = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i != text.Length && text[i] != '\n')
            {
                continue;
            }

            var line = text.AsSpan(lineStart, i - lineStart).TrimEnd();
            if (line.Length == 0)
            {
                blankRun++;
                if (blankRun <= 1)
                {
                    sb.Append('\n');
                }
            }
            else
            {
                blankRun = 0;
                sb.Append(line).Append('\n');
            }

            lineStart = i + 1;
        }

        return sb.ToString().Trim();
    }

}
