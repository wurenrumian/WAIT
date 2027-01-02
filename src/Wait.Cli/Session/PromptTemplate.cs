using System.Globalization;
using System.Text;

namespace Wait.Cli.Session;

/// <summary>Thrown when a prompt template is malformed or a strict render hits an undefined value.</summary>
public sealed class PromptTemplateException : Exception
{
    public PromptTemplateException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Minimal Jinja subset used by the bundled and user-authored system prompt templates:
/// <c>{{ path | filter }}</c>, <c>{% if %}/{% elif %}/{% else %}/{% endif %}</c>,
/// <c>{% for x in xs [sep "…"] %}/{% endfor %}</c>, <c>and/or/not/in/==/!=</c>, <c>??</c>,
/// <c>default</c>/<c>join</c>/<c>verbatim</c> filters. Lines that hold only block tags
/// contribute no line break of their own; rendered output is normalised to single blank lines.
/// </summary>
public static class PromptTemplate
{
    private const string ResourcePrefix = "Wait.Prompts.";

    private static readonly Dictionary<string, string> BundledCache = new(StringComparer.Ordinal);

    /// <summary>Loads an embedded prompt template by stem (e.g. <c>system-prompt</c>).</summary>
    public static string LoadBundled(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        lock (BundledCache)
        {
            if (BundledCache.TryGetValue(name, out var cached))
            {
                return cached;
            }

            var resource = ResourcePrefix + name + ".md";
            using var stream = typeof(PromptTemplate).Assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"Bundled prompt template not found: {resource}");
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            BundledCache[name] = text;
            return text;
        }
    }

    /// <summary>Renders a template. In lenient mode (user-authored templates) missing values render empty instead of throwing.</summary>
    public static string Render(string template, IReadOnlyDictionary<string, object?> data, bool lenient = false)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(data);

        var tokens = Tokenize(StripStandaloneTagLineBreaks(template));
        var parser = new Parser(tokens, lenient);
        var nodes = parser.ParseNodesCore(stopTags: null).Nodes;
        var output = new StringBuilder(template.Length + 64);
        var scope = new Scope(data, lenient);
        RenderNodes(nodes, scope, output);
        return NormalizeLayout(output.ToString());
    }

    /// <summary>Collapses whitespace-only artifacts of template rendering: trailing spaces, 3+ newlines, outer whitespace.</summary>
    public static string NormalizeLayout(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        var newlines = 0;
        var lineStart = true;
        foreach (var raw in text)
        {
            var c = raw == '\r' ? '\n' : raw;
            if (c == '\n')
            {
                // Trim trailing spaces/tabs already written on this line.
                while (builder.Length > 0 && builder[^1] is ' ' or '\t')
                {
                    builder.Length--;
                }

                if (++newlines > 2)
                {
                    continue;
                }

                builder.Append('\n');
                lineStart = true;
                continue;
            }

            if (lineStart)
            {
                if (c is ' ' or '\t')
                {
                    continue;
                }

                lineStart = false;
            }

            newlines = 0;
            builder.Append(c);
        }

        var result = builder.ToString();
        while (result.Length > 0 && result[^1] is '\n' or ' ' or '\t')
        {
            result = result[..^1];
        }

        return result;
    }

    // ------------------------------------------------------------------ layout preprocessing

    /// <summary>
    /// Removes the line break after source lines that contain only block tags (<c>{% … %}</c> / comments),
    /// so block statements leave no blank lines of their own.
    /// </summary>
    private static string StripStandaloneTagLineBreaks(string source)
    {
        if (source.Contains("{%", StringComparison.Ordinal) is false && source.Contains("{#", StringComparison.Ordinal) is false)
        {
            return source;
        }

        var output = new StringBuilder(source.Length);
        var index = 0;
        while (index < source.Length)
        {
            var lineEnd = source.IndexOf('\n', index);
            var hasNewline = lineEnd >= 0;
            var end = hasNewline ? lineEnd : source.Length;
            var line = source.AsSpan(index, end - index);
            if (hasNewline && line.EndsWith("\r", StringComparison.Ordinal))
            {
                line = line[..^1];
            }

            if (hasNewline && IsOnlyBlockTags(line))
            {
                output.Append(line.ToString().Trim());
            }
            else
            {
                output.Append(line);
                if (hasNewline)
                {
                    output.Append('\n');
                }
            }

            index = hasNewline ? lineEnd + 1 : source.Length;
        }

        return output.ToString();
    }

    private static bool IsOnlyBlockTags(ReadOnlySpan<char> line)
    {
        var i = 0;
        var sawTag = false;
        while (i < line.Length)
        {
            while (i < line.Length && line[i] is ' ' or '\t')
            {
                i++;
            }

            if (i >= line.Length)
            {
                break;
            }

            if (line[i] != '{' || i + 1 >= line.Length || line[i + 1] is not ('%' or '#'))
            {
                return false;
            }

            var close = line[i + 1] == '%' ? "%}" : "#}";
            var rest = line[(i + 2)..];
            var closeIndex = rest.IndexOf(close, StringComparison.Ordinal);
            if (closeIndex < 0)
            {
                return false;
            }

            sawTag = true;
            i += 2 + closeIndex + close.Length;
        }

        return sawTag;
    }

    // ------------------------------------------------------------------ lexer

    private enum TokenKind
    {
        Text,
        Output,
        Tag,
    }

    private readonly record struct Token(TokenKind Kind, string Value);

    private static List<Token> Tokenize(string source)
    {
        var tokens = new List<Token>();
        var text = new StringBuilder();
        var i = 0;
        while (i < source.Length)
        {
            var open = source.IndexOf('{', i);
            if (open < 0 || open + 1 >= source.Length || source[open + 1] is not ('{' or '%' or '#'))
            {
                text.Append(source, i, source.Length - i);
                break;
            }

            if (open > i)
            {
                text.Append(source, i, open - i);
            }

            var marker = source[open + 1];
            var closing = marker switch
            {
                '{' => "}}",
                '%' => "%}",
                _ => "#}",
            };
            var close = FindClosing(source, open + 2, closing);
            if (close < 0)
            {
                throw new PromptTemplateException($"Unclosed template tag starting at offset {open}.");
            }

            var code = source[(open + 2)..close];
            if (marker == '#')
            {
                // comment: drop
            }
            else
            {
                if (text.Length > 0)
                {
                    tokens.Add(new Token(TokenKind.Text, text.ToString()));
                    text.Clear();
                }

                tokens.Add(new Token(marker == '{' ? TokenKind.Output : TokenKind.Tag, code));
            }

            i = close + closing.Length;
        }

        if (text.Length > 0)
        {
            tokens.Add(new Token(TokenKind.Text, text.ToString()));
        }

        return tokens;
    }

    private static int FindClosing(string source, int start, string closing)
    {
        char? quote = null;
        var depth = 0;
        for (var i = start; i < source.Length; i++)
        {
            var c = source[i];
            if (quote is not null)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = null;
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
                continue;
            }

            if (depth == 0 && string.CompareOrdinal(source, i, closing, 0, closing.Length) == 0)
            {
                return i;
            }

            if (c == '{')
            {
                depth++;
            }
            else if (c == '}' && depth > 0)
            {
                depth--;
            }
        }

        return -1;
    }

    // ------------------------------------------------------------------ parser

    private abstract class Node;

    private sealed class TextNode(string text) : Node
    {
        public string Text { get; } = text;
    }

    private sealed class OutputNode(Expr expr) : Node
    {
        public Expr Expr { get; } = expr;
    }

    private sealed class IfNode(IReadOnlyList<(Expr Test, List<Node> Body)> branches, List<Node> otherwise) : Node
    {
        public IReadOnlyList<(Expr Test, List<Node> Body)> Branches { get; } = branches;

        public List<Node> Otherwise { get; } = otherwise;
    }

    private sealed class ForNode(string variable, Expr iterable, Expr? separator, List<Node> body) : Node
    {
        public string Variable { get; } = variable;

        public Expr Iterable { get; } = iterable;

        public Expr? Separator { get; } = separator;

        public List<Node> Body { get; } = body;
    }

    private sealed class Parser(List<Token> tokens, bool lenient)
    {
        private int _index;

        public (List<Node> Nodes, string StopKeyword, string StopRest) ParseNodesCore(string[]? stopTags)
        {
            var nodes = new List<Node>();
            while (_index < tokens.Count)
            {
                var token = tokens[_index++];
                switch (token.Kind)
                {
                    case TokenKind.Text:
                        nodes.Add(new TextNode(token.Value));
                        break;
                    case TokenKind.Output:
                        nodes.Add(new OutputNode(ParseExpressionSource(token.Value)));
                        break;
                    case TokenKind.Tag:
                    {
                        var code = token.Value.Trim();
                        if (code.Length == 0)
                        {
                            break;
                        }

                        var keyword = ReadKeyword(code, out var rest);
                        if (stopTags is not null && Array.IndexOf(stopTags, keyword) >= 0)
                        {
                            return (nodes, keyword, rest);
                        }

                        switch (keyword)
                        {
                            case "if":
                                nodes.Add(ParseIf(rest));
                                break;
                            case "for":
                                nodes.Add(ParseFor(rest));
                                break;
                            case "slot":
                                // Code-injected anchor; w8 has no runtime slot content, render nothing.
                                break;
                            case "raw":
                                ParseRawInto(nodes);
                                break;
                            default:
                                throw new PromptTemplateException($"Unexpected template tag '{keyword}'.");
                        }

                        break;
                    }
                }
            }

            if (stopTags is not null)
            {
                throw new PromptTemplateException($"Missing closing tag (expected one of: {string.Join(", ", stopTags)}).");
            }

            return (nodes, string.Empty, string.Empty);
        }

        private IfNode ParseIf(string condition)
        {
            var branches = new List<(Expr Test, List<Node> Body)>();
            var test = ParseExpressionSource(condition);
            while (true)
            {
                var (body, stopKeyword, stopRest) = ParseNodesCore(["elif", "else", "endif"]);
                branches.Add((test, body));
                if (stopKeyword == "elif")
                {
                    test = ParseExpressionSource(stopRest);
                    continue;
                }

                var otherwise = new List<Node>();
                if (stopKeyword == "else")
                {
                    (otherwise, _, _) = ParseNodesCore(["endif"]);
                }

                return new IfNode(branches, otherwise);
            }
        }

        private ForNode ParseFor(string clause)
        {
            // "x in expr" optionally followed by `sep <expr>`
            var tokensOfClause = TokenizeExpression(clause);
            if (tokensOfClause.Count < 2 || tokensOfClause[0].Kind != ExprTokenKind.Name)
            {
                throw new PromptTemplateException("Invalid {% for %} tag: expected '<name> in <expr>'.");
            }

            var cursor = 0;
            var variable = tokensOfClause[cursor++].Value;
            ExpectName(tokensOfClause, ref cursor, "in");
            var exprTokens = new List<ExprToken>();
            Expr? separator = null;
            while (cursor < tokensOfClause.Count)
            {
                if (tokensOfClause[cursor].Value == "sep")
                {
                    var separatorTokens = tokensOfClause[(cursor + 1)..];
                    separator = ParseExpressionTokens(separatorTokens);
                    cursor = tokensOfClause.Count;
                    break;
                }

                exprTokens.Add(tokensOfClause[cursor++]);
            }

            if (exprTokens.Count == 0)
            {
                throw new PromptTemplateException("Missing iterable expression in {% for %} tag.");
            }

            var iterable = ParseExpressionTokens(exprTokens);
            var (body, _, _) = ParseNodesCore(["endfor"]);
            return new ForNode(variable, iterable, separator, body);
        }

        private void ParseRawInto(List<Node> nodes)
        {
            var builder = new StringBuilder();
            while (_index < tokens.Count)
            {
                var token = tokens[_index++];
                if (token.Kind == TokenKind.Tag && token.Value.Trim() == "endraw")
                {
                    if (builder.Length > 0)
                    {
                        nodes.Add(new TextNode(builder.ToString()));
                    }

                    return;
                }

                builder.Append(token.Kind switch
                {
                    TokenKind.Text => token.Value,
                    TokenKind.Output => "{{" + token.Value + "}}",
                    _ => "{%" + token.Value + "%}",
                });
            }

            throw new PromptTemplateException("Missing {% endraw %}.");
        }

        private static string ReadKeyword(string code, out string rest)
        {
            var i = 0;
            while (i < code.Length && (char.IsLetterOrDigit(code[i]) || code[i] == '_'))
            {
                i++;
            }

            var keyword = code[..i];
            rest = code[i..].Trim();
            return keyword;
        }

        private static void ExpectName(List<ExprToken> tokens, ref int cursor, string expected)
        {
            if (cursor >= tokens.Count || tokens[cursor].Kind != ExprTokenKind.Name || !string.Equals(tokens[cursor].Value, expected, StringComparison.Ordinal))
            {
                throw new PromptTemplateException($"Expected '{expected}' in for tag.");
            }

            cursor++;
        }

        private Expr ParseExpressionSource(string source)
        {
            var list = TokenizeExpression(source);
            if (list.Count == 0)
            {
                throw new PromptTemplateException("Empty template expression.");
            }

            var cursor = 0;
            var expr = ParseOr(list, ref cursor);
            if (cursor != list.Count)
            {
                throw new PromptTemplateException($"Unexpected token '{list[cursor].Value}' in template expression.");
            }

            return expr;
        }

        private Expr ParseExpressionTokens(List<ExprToken> tokens)
        {
            if (tokens.Count == 0)
            {
                throw new PromptTemplateException("Empty template expression.");
            }

            var cursor = 0;
            var expr = ParseOr(tokens, ref cursor);
            if (cursor != tokens.Count)
            {
                throw new PromptTemplateException($"Unexpected token '{tokens[cursor].Value}' in template expression.");
            }

            return expr;
        }

        private Expr ParseOr(List<ExprToken> tokens, ref int cursor)
        {
            var left = ParseAnd(tokens, ref cursor);
            while (cursor < tokens.Count && tokens[cursor] is { Kind: ExprTokenKind.Name, Value: "or" })
            {
                cursor++;
                left = new LogicalExpr(left, ParseAnd(tokens, ref cursor), isAnd: false);
            }

            return left;
        }

        private Expr ParseAnd(List<ExprToken> tokens, ref int cursor)
        {
            var left = ParseNot(tokens, ref cursor);
            while (cursor < tokens.Count && tokens[cursor] is { Kind: ExprTokenKind.Name, Value: "and" })
            {
                cursor++;
                left = new LogicalExpr(left, ParseNot(tokens, ref cursor), isAnd: true);
            }

            return left;
        }

        private Expr ParseNot(List<ExprToken> tokens, ref int cursor)
        {
            if (cursor < tokens.Count && tokens[cursor] is { Kind: ExprTokenKind.Name, Value: "not" })
            {
                cursor++;
                return new NotExpr(ParseNot(tokens, ref cursor));
            }

            return ParseComparison(tokens, ref cursor);
        }

        private Expr ParseComparison(List<ExprToken> tokens, ref int cursor)
        {
            var left = ParseCoalesce(tokens, ref cursor);
            if (cursor < tokens.Count)
            {
                var token = tokens[cursor];
                if (token is { Kind: ExprTokenKind.Name, Value: "in" })
                {
                    cursor++;
                    return new BinaryExpr(left, ParseCoalesce(tokens, ref cursor), BinaryOp.In);
                }

                if (token.Kind == ExprTokenKind.Operator && token.Value is "==" or "!=")
                {
                    cursor++;
                    return new BinaryExpr(left, ParseCoalesce(tokens, ref cursor), token.Value == "==" ? BinaryOp.Equal : BinaryOp.NotEqual);
                }
            }

            return left;
        }

        private Expr ParseCoalesce(List<ExprToken> tokens, ref int cursor)
        {
            var left = ParseFilter(tokens, ref cursor);
            while (cursor < tokens.Count && tokens[cursor] is { Kind: ExprTokenKind.Operator, Value: "??" })
            {
                cursor++;
                left = new CoalesceExpr(left, ParseFilter(tokens, ref cursor));
            }

            return left;
        }

        private Expr ParseFilter(List<ExprToken> tokens, ref int cursor)
        {
            var value = ParsePrimary(tokens, ref cursor);
            while (cursor < tokens.Count && tokens[cursor] is { Kind: ExprTokenKind.Operator, Value: "|" })
            {
                cursor++;
                if (cursor >= tokens.Count || tokens[cursor].Kind != ExprTokenKind.Name)
                {
                    throw new PromptTemplateException("Expected filter name after '|'.");
                }

                var name = tokens[cursor++].Value;
                var args = new List<Expr>();
                if (cursor < tokens.Count && tokens[cursor] is { Kind: ExprTokenKind.Operator, Value: "(" })
                {
                    cursor++;
                    if (cursor < tokens.Count && tokens[cursor] is not { Kind: ExprTokenKind.Operator, Value: ")" })
                    {
                        while (true)
                        {
                            args.Add(ParseOr(tokens, ref cursor));
                            if (cursor < tokens.Count && tokens[cursor].Value == ",")
                            {
                                cursor++;
                                continue;
                            }

                            break;
                        }
                    }

                    if (cursor >= tokens.Count || tokens[cursor].Value != ")")
                    {
                        throw new PromptTemplateException("Missing ')' after filter arguments.");
                    }

                    cursor++;
                }

                value = new FilterExpr(value, name, args, lenient);
            }

            return value;
        }

        private Expr ParsePrimary(List<ExprToken> tokens, ref int cursor)
        {
            if (cursor >= tokens.Count)
            {
                throw new PromptTemplateException("Unexpected end of template expression.");
            }

            var token = tokens[cursor++];
            Expr expr;
            switch (token.Kind)
            {
                case ExprTokenKind.String:
                    expr = new LiteralExpr(token.Value);
                    break;
                case ExprTokenKind.Number:
                    if (!long.TryParse(token.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                    {
                        throw new PromptTemplateException($"Invalid integer literal '{token.Value}' in template expression.");
                    }

                    expr = new LiteralExpr(number);
                    break;
                case ExprTokenKind.Name:
                    expr = token.Value switch
                    {
                        "true" => new LiteralExpr(true),
                        "false" => new LiteralExpr(false),
                        "null" or "none" => new LiteralExpr(null),
                        _ => new NameExpr(token.Value),
                    };
                    break;
                case ExprTokenKind.Operator when token.Value == "(":
                    expr = ParseOr(tokens, ref cursor);
                    if (cursor >= tokens.Count || tokens[cursor].Value != ")")
                    {
                        throw new PromptTemplateException("Missing ')' in template expression.");
                    }

                    cursor++;
                    break;
                case ExprTokenKind.Operator when token.Value == "[":
                    var items = new List<Expr>();
                    if (cursor < tokens.Count && tokens[cursor].Value != "]")
                    {
                        while (true)
                        {
                            items.Add(ParseOr(tokens, ref cursor));
                            if (cursor < tokens.Count && tokens[cursor].Value == ",")
                            {
                                cursor++;
                                continue;
                            }

                            break;
                        }
                    }

                    if (cursor >= tokens.Count || tokens[cursor].Value != "]")
                    {
                        throw new PromptTemplateException("Missing ']' in template expression.");
                    }

                    cursor++;
                    expr = new ListExpr(items);
                    break;
                default:
                    throw new PromptTemplateException($"Unexpected token '{token.Value}' in template expression.");
            }

            // Member accessors: .name and [expr]
            while (cursor < tokens.Count)
            {
                if (tokens[cursor] is { Kind: ExprTokenKind.Operator, Value: "." })
                {
                    cursor++;
                    if (cursor >= tokens.Count || tokens[cursor].Kind != ExprTokenKind.Name)
                    {
                        throw new PromptTemplateException("Expected property name after '.'.");
                    }

                    expr = new MemberExpr(expr, tokens[cursor++].Value, lenient);
                    continue;
                }

                if (tokens[cursor] is { Kind: ExprTokenKind.Operator, Value: "[" })
                {
                    cursor++;
                    var index = ParseOr(tokens, ref cursor);
                    if (cursor >= tokens.Count || tokens[cursor].Value != "]")
                    {
                        throw new PromptTemplateException("Missing ']' in template expression.");
                    }

                    cursor++;
                    expr = new IndexExpr(expr, index, lenient);
                    continue;
                }

                break;
            }

            return expr;
        }
    }

    // ------------------------------------------------------------------ expression tokens

    private enum ExprTokenKind
    {
        Name,
        String,
        Number,
        Operator,
    }

    private readonly record struct ExprToken(ExprTokenKind Kind, string Value);

    private static List<ExprToken> TokenizeExpression(string source)
    {
        var list = new List<ExprToken>();
        var i = 0;
        while (i < source.Length)
        {
            var c = source[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c is '"' or '\'')
            {
                var quote = c;
                var builder = new StringBuilder();
                i++;
                var closed = false;
                while (i < source.Length)
                {
                    var ch = source[i++];
                    if (ch == '\\' && i < source.Length)
                    {
                        builder.Append(source[i++]);
                        continue;
                    }

                    if (ch == quote)
                    {
                        closed = true;
                        break;
                    }

                    builder.Append(ch);
                }

                if (!closed)
                {
                    throw new PromptTemplateException("Unclosed string literal in template expression.");
                }

                list.Add(new ExprToken(ExprTokenKind.String, builder.ToString()));
                continue;
            }

            if (char.IsDigit(c))
            {
                var start = i;
                while (i < source.Length && char.IsDigit(source[i]))
                {
                    i++;
                }

                list.Add(new ExprToken(ExprTokenKind.Number, source[start..i]));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_'))
                {
                    i++;
                }

                list.Add(new ExprToken(ExprTokenKind.Name, source[start..i]));
                continue;
            }

            if (i + 1 < source.Length && source[i..(i + 2)] is "==" or "!=" or "??")
            {
                list.Add(new ExprToken(ExprTokenKind.Operator, source[i..(i + 2)]));
                i += 2;
                continue;
            }

            if (c is '.' or ',' or '(' or ')' or '[' or ']' or '|')
            {
                list.Add(new ExprToken(ExprTokenKind.Operator, c.ToString()));
                i++;
                continue;
            }

            throw new PromptTemplateException($"Unexpected character '{c}' in template expression.");
        }

        return list;
    }

    // ------------------------------------------------------------------ evaluation

    private sealed class Scope(IReadOnlyDictionary<string, object?> root, bool lenient)
    {
        private readonly List<(string Name, object? Value)> _locals = [];

        public bool Lenient { get; } = lenient;

        public object? Get(string name)
        {
            for (var i = _locals.Count - 1; i >= 0; i--)
            {
                if (_locals[i].Name == name)
                {
                    return _locals[i].Value;
                }
            }

            if (root.TryGetValue(name, out var value))
            {
                return value;
            }

            if (Lenient)
            {
                return null;
            }

            throw new PromptTemplateException($"Undefined template variable '{name}'.");
        }

        public void Push(string name, object? value) => _locals.Add((name, value));

        public void Pop() => _locals.RemoveAt(_locals.Count - 1);
    }

    private abstract class Expr
    {
        public abstract object? Evaluate(Scope scope);
    }

    private sealed class LiteralExpr(object? value) : Expr
    {
        public override object? Evaluate(Scope scope) => value;
    }

    private sealed class NameExpr(string name) : Expr
    {
        public override object? Evaluate(Scope scope) => scope.Get(name);
    }

    private sealed class ListExpr(List<Expr> items) : Expr
    {
        public override object? Evaluate(Scope scope) => items.Select(item => item.Evaluate(scope)).ToList();
    }

    private sealed class MemberExpr(Expr target, string name, bool lenient) : Expr
    {
        public override object? Evaluate(Scope scope)
        {
            var value = target.Evaluate(scope);
            switch (value)
            {
                case null when lenient || scope.Lenient:
                    return null;
                case IReadOnlyDictionary<string, object?> map:
                    if (map.TryGetValue(name, out var found))
                    {
                        return found;
                    }

                    return lenient || scope.Lenient ? null : throw new PromptTemplateException($"Missing template property '{name}'.");
                default:
                    return lenient || scope.Lenient ? null : throw new PromptTemplateException($"Cannot read '.{name}' from template value.");
            }
        }
    }

    private sealed class IndexExpr(Expr target, Expr index, bool lenient) : Expr
    {
        public override object? Evaluate(Scope scope)
        {
            var value = target.Evaluate(scope);
            var key = index.Evaluate(scope);
            switch (value)
            {
                case IReadOnlyList<object?> list:
                {
                    long? idx = key switch
                    {
                        long l => l,
                        int i => i,
                        _ => null,
                    };
                    if (idx is long lVal && lVal >= 0 && lVal < list.Count)
                    {
                        return list[(int)lVal];
                    }

                    return lenient || scope.Lenient ? null : throw new PromptTemplateException("Template list index out of range.");
                }
                case IReadOnlyDictionary<string, object?> map:
                {
                    var name = Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty;
                    if (map.TryGetValue(name, out var found))
                    {
                        return found;
                    }

                    return lenient || scope.Lenient ? null : throw new PromptTemplateException($"Missing template property '{name}'.");
                }
                default:
                    return lenient || scope.Lenient ? null : throw new PromptTemplateException("Cannot index template value.");
            }
        }
    }

    private enum BinaryOp
    {
        In,
        Equal,
        NotEqual,
    }

    private sealed class BinaryExpr(Expr left, Expr right, BinaryOp op) : Expr
    {
        public override object? Evaluate(Scope scope)
        {
            var lhs = left.Evaluate(scope);
            var rhs = right.Evaluate(scope);
            switch (op)
            {
                case BinaryOp.In:
                    return Contains(rhs, lhs);
                case BinaryOp.Equal:
                    return AreEqual(lhs, rhs);
                default:
                    return !AreEqual(lhs, rhs);
            }
        }

        private static bool Contains(object? container, object? item)
        {
            var key = Convert.ToString(item, CultureInfo.InvariantCulture) ?? string.Empty;
            switch (container)
            {
                case IReadOnlyList<object?> list:
                    return list.Any(entry => string.Equals(Convert.ToString(entry, CultureInfo.InvariantCulture), key, StringComparison.Ordinal));
                case IReadOnlyDictionary<string, object?> map:
                    return map.ContainsKey(key);
                case string text:
                    return text.Contains(key, StringComparison.Ordinal);
                default:
                    return false;
            }
        }

        private static bool AreEqual(object? lhs, object? rhs)
        {
            if (lhs is null || rhs is null)
            {
                return lhs is null && rhs is null;
            }

            if (lhs is string || rhs is string)
            {
                return string.Equals(
                    Convert.ToString(lhs, CultureInfo.InvariantCulture),
                    Convert.ToString(rhs, CultureInfo.InvariantCulture),
                    StringComparison.Ordinal);
            }

            if (lhs is int or long && rhs is int or long)
            {
                return Convert.ToInt64(lhs, CultureInfo.InvariantCulture) == Convert.ToInt64(rhs, CultureInfo.InvariantCulture);
            }

            return Equals(lhs, rhs);
        }
    }

    private sealed class LogicalExpr(Expr left, Expr right, bool isAnd) : Expr
    {
        public override object? Evaluate(Scope scope)
        {
            var first = left.Evaluate(scope);
            if (isAnd)
            {
                return IsTruthy(first) ? right.Evaluate(scope) : first;
            }

            return IsTruthy(first) ? first : right.Evaluate(scope);
        }
    }

    private sealed class NotExpr(Expr operand) : Expr
    {
        public override object? Evaluate(Scope scope) => !IsTruthy(operand.Evaluate(scope));
    }

    private sealed class CoalesceExpr(Expr left, Expr right) : Expr
    {
        public override object? Evaluate(Scope scope)
        {
            var value = left.Evaluate(scope);
            return value ?? right.Evaluate(scope);
        }
    }

    private sealed class FilterExpr(Expr target, string name, List<Expr> args, bool lenient) : Expr
    {
        public override object? Evaluate(Scope scope)
        {
            var value = target.Evaluate(scope);
            switch (name)
            {
                case "default":
                {
                    var fallback = args.Count > 0 ? args[0].Evaluate(scope) : string.Empty;
                    if (value is null || (value is string s && s.Length == 0))
                    {
                        return fallback;
                    }

                    return value;
                }
                case "join":
                {
                    var separator = args.Count > 0 ? Convert.ToString(args[0].Evaluate(scope), CultureInfo.InvariantCulture) ?? string.Empty : string.Empty;
                    if (value is IReadOnlyList<object?> list)
                    {
                        return string.Join(separator, list.Select(entry => Convert.ToString(entry, CultureInfo.InvariantCulture) ?? string.Empty));
                    }

                    if (value is null && (lenient || scope.Lenient))
                    {
                        return string.Empty;
                    }

                    return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                }
                case "verbatim":
                case "format":
                    return value;
                default:
                    if (lenient || scope.Lenient)
                    {
                        return value;
                    }

                    throw new PromptTemplateException($"Unknown template filter '{name}'.");
            }
        }
    }

    private static bool IsTruthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        long n => n != 0,
        int i => i != 0,
        IReadOnlyList<object?> list => list.Count > 0,
        IReadOnlyDictionary<string, object?> map => map.Count > 0,
        _ => true,
    };

    private static void RenderNodes(IEnumerable<Node> nodes, Scope scope, StringBuilder output)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case TextNode text:
                    output.Append(text.Text);
                    break;
                case OutputNode outputNode:
                    output.Append(ToOutputString(outputNode.Expr.Evaluate(scope), scope));
                    break;
                case IfNode ifNode:
                {
                    var matched = false;
                    foreach (var (test, body) in ifNode.Branches)
                    {
                        if (IsTruthy(test.Evaluate(scope)))
                        {
                            RenderNodes(body, scope, output);
                            matched = true;
                            break;
                        }
                    }

                    if (!matched)
                    {
                        RenderNodes(ifNode.Otherwise, scope, output);
                    }

                    break;
                }
                case ForNode forNode:
                {
                    var iterable = forNode.Iterable.Evaluate(scope);
                    IReadOnlyList<object?> items;
                    switch (iterable)
                    {
                        case null when scope.Lenient:
                            items = [];
                            break;
                        case IReadOnlyList<object?> list:
                            items = list;
                            break;
                        case IEnumerable<object?> sequence:
                            items = sequence.ToList();
                            break;
                        default:
                            throw new PromptTemplateException("Template 'for' expects a list.");
                    }

                    var separator = forNode.Separator is null ? null : ToOutputString(forNode.Separator.Evaluate(scope), scope);
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (i > 0 && separator is not null)
                        {
                            output.Append(separator);
                        }

                        scope.Push(forNode.Variable, items[i]);
                        try
                        {
                            RenderNodes(forNode.Body, scope, output);
                        }
                        finally
                        {
                            scope.Pop();
                        }
                    }

                    break;
                }
            }
        }
    }

    private static string ToOutputString(object? value, Scope scope)
    {
        switch (value)
        {
            case null:
                if (scope.Lenient)
                {
                    return string.Empty;
                }

                throw new PromptTemplateException("Template output value is undefined.");
            case string s:
                return s;
            case bool b:
                return b ? "true" : "false";
            case long l:
                return l.ToString(CultureInfo.InvariantCulture);
            default:
                if (scope.Lenient)
                {
                    return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                }

                throw new PromptTemplateException("Template output value must be a string.");
        }
    }
}
