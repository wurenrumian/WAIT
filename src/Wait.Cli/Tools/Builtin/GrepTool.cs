using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Session;

namespace Wait.Cli.Tools.Builtin;

public sealed class GrepTool : ITool
{
    private readonly ISearchEngine _searchEngine;
    private readonly WaitConfig _config;
    private readonly string? _sessionRoot;

    public GrepTool(ISearchEngine searchEngine, WaitConfig config) : this(searchEngine, config, sessionRoot: null)
    {
    }

    public GrepTool(ISearchEngine searchEngine, WaitConfig config, string? sessionRoot)
    {
        _searchEngine = searchEngine;
        _config = config;
        _sessionRoot = string.IsNullOrWhiteSpace(sessionRoot) ? null : sessionRoot;
    }

    public string Name => "grep";

    public string Description =>
        "Search file contents under the working directory by regular expression or literal text, with optional glob include filter and context lines.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"pattern":{"type":"string","description":"Regular expression (or literal text when literal=true) to search for"},"path":{"type":"string","description":"Root directory (defaults to cwd)"},"include":{"type":"string","description":"Glob filter for file paths, e.g. *.cs"},"literal":{"type":"boolean","default":false,"description":"Treat pattern as literal text instead of a regular expression (default false)"},"caseSensitive":{"type":"boolean","default":true,"description":"Case-sensitive matching (default true)"},"limit":{"type":"integer","minimum":1,"default":100,"description":"Maximum matches to return (default 100)"},"context":{"type":"integer","minimum":0,"description":"Lines of context before and after each match"}},"required":["pattern"]}""";

    public string PermissionAction => "grep";

    public string PermissionResource(JsonElement arguments, string cwd) =>
        ToolArguments.TryReadString(arguments, "pattern");

    public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        var args = invocation.Arguments;
        if (!ToolArguments.IsObject(args))
        {
            return Task.FromResult(ToolArguments.Error("Arguments must be a JSON object."));
        }

        if (!ToolArguments.TryGetRequiredString(args, "pattern", out var pattern, out var error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        if (pattern.Length == 0)
        {
            return Task.FromResult(ToolArguments.Error("Argument 'pattern' must not be empty."));
        }

        if (!ToolArguments.TryGetOptionalString(args, "path", out var rawPath, out error) ||
            !ToolArguments.TryGetOptionalString(args, "include", out var include, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        // OpenCode's `literal` defaults to false (regex mode). Legacy `regex` is the inverse.
        bool literal;
        if (ToolArguments.HasNonNullProperty(args, "literal"))
        {
            if (!ToolArguments.TryGetOptionalBool(args, "literal", out var literalOpt, out error))
            {
                return Task.FromResult(ToolArguments.Error(error));
            }

            literal = literalOpt ?? false;
        }
        else if (ToolArguments.HasNonNullProperty(args, "regex"))
        {
            if (!ToolArguments.TryGetOptionalBool(args, "regex", out var regexOpt, out error))
            {
                return Task.FromResult(ToolArguments.Error(error));
            }

            literal = !(regexOpt ?? false);
        }
        else
        {
            literal = false;
        }

        if (!ToolArguments.TryGetOptionalBoolAlias(args, "caseSensitive", "case_sensitive", out var caseSensitiveOpt, out error) ||
            !ToolArguments.TryGetOptionalInt(args, "limit", out var limitOpt, out error) ||
            !ToolArguments.TryGetOptionalInt(args, "context", out var contextOpt, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        var context = contextOpt ?? 0;
        if (context < 0)
        {
            return Task.FromResult(ToolArguments.Error("Argument 'context' must be >= 0."));
        }

        var defaultLimit = _config.ToolOutput?.GrepLimit ?? 100;
        if (defaultLimit <= 0)
        {
            defaultLimit = 100;
        }

        var limit = limitOpt ?? defaultLimit;
        if (limit < 1)
        {
            return Task.FromResult(ToolArguments.Error("Argument 'limit' must be >= 1."));
        }

        if (!string.IsNullOrWhiteSpace(rawPath) && rawPath.StartsWith("wait://", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(GrepWaitSession(
                invocation,
                rawPath,
                pattern,
                literal,
                caseSensitiveOpt ?? true,
                context,
                limit));
        }

        string root;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            root = invocation.Cwd;
        }
        else if (!ToolArguments.TryResolvePath(invocation.Cwd, rawPath, out root, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        var maxResults = limit == int.MaxValue ? limit : limit + 1;
        IReadOnlyList<GrepMatch> matches;
        try
        {
            if (File.Exists(root))
            {
                if (!string.IsNullOrWhiteSpace(include) &&
                    !PermissionEngine.WildcardMatch(include, Path.GetFileName(root)))
                {
                    matches = [];
                }
                else
                {
                    matches = GrepSingleFile(
                        root,
                        rawPath ?? root,
                        pattern,
                        literal,
                        caseSensitiveOpt ?? true,
                        context,
                        maxResults);
                }
            }
            else
            {
                if (!Directory.Exists(root))
                {
                    return Task.FromResult(ToolArguments.Error($"Directory not found: {rawPath ?? root}"));
                }

                matches = _searchEngine.Grep(
                    root,
                    pattern,
                    include,
                    isRegex: !literal,
                    caseSensitive: caseSensitiveOpt ?? true,
                    context,
                    maxResults,
                    ct);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException or IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(ToolArguments.Error($"Grep failed: {ex.Message}"));
        }

        if (matches.Count == 0)
        {
            return Task.FromResult(new ToolResult("No matches found.", IsError: false, Kind: "search"));
        }

        var truncated = matches.Count > limit;
        var shown = truncated ? limit : matches.Count;
        var builder = new StringBuilder();
        for (var i = 0; i < shown; i++)
        {
            var match = matches[i];
            if (i > 0)
            {
                builder.Append('\n');
            }

            builder.Append(match.Path)
                .Append(':')
                .Append(match.LineNumber)
                .Append(": ")
                .Append(match.Line);
        }

        if (truncated)
        {
            builder.Append("\n[Showing first ")
                .Append(shown)
                .Append(" matches. Increase 'limit' to see more.]");
        }

        return Task.FromResult(new ToolResult(builder.ToString(), IsError: false, Kind: "search"));
    }

    private static List<GrepMatch> GrepSingleFile(
        string fullPath,
        string displayPath,
        string pattern,
        bool literal,
        bool caseSensitive,
        int contextLines,
        int maxResults)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Failed to read '{displayPath}': {ex.Message}", ex);
        }

        var regexPattern = literal ? Regex.Escape(pattern) : pattern;
        var options = RegexOptions.CultureInvariant |
                      (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
        var matcher = new Regex(regexPattern, options, TimeSpan.FromSeconds(2));
        var matches = new List<GrepMatch>();
        var lastEmitted = 0;
        for (var i = 0; i < lines.Length && matches.Count < maxResults; i++)
        {
            if (!matcher.IsMatch(lines[i]))
            {
                continue;
            }

            var start = Math.Max(0, i - contextLines);
            var end = Math.Min(lines.Length - 1, i + contextLines);
            for (var k = start; k <= end && matches.Count < maxResults; k++)
            {
                var lineNumber = k + 1;
                if (lineNumber <= lastEmitted)
                {
                    continue;
                }

                matches.Add(new GrepMatch(displayPath, lineNumber, lines[k]));
                lastEmitted = lineNumber;
            }
        }

        return matches;
    }

    private ToolResult GrepWaitSession(
        ToolInvocation invocation,
        string rawPath,
        string pattern,
        bool literal,
        bool caseSensitive,
        int contextLines,
        int limit)
    {
        var sessionRoot = ResolveSessionRoot(invocation);
        var resolved = SessionSelector.Resolve(rawPath, sessionRoot, invocation.SessionId);
        if (resolved.Status != SessionSelectorStatus.Ok)
        {
            return ToolArguments.Error(resolved.Error ?? $"Invalid wait://session URI: {rawPath}");
        }

        var store = SessionStore.Open(sessionRoot, resolved.SessionId);
        if (store is null)
        {
            return ToolArguments.Error($"Session not found: {resolved.SessionId}");
        }

        string rendered;
        using (store)
        {
            rendered = SessionSelector.RenderSessionText(store);
        }

        var regexPattern = literal ? Regex.Escape(pattern) : pattern;
        var options = RegexOptions.CultureInvariant |
                      (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
        var maxResults = limit == int.MaxValue ? limit : limit + 1;
        List<GrepMatch> matches;
        try
        {
            var matcher = new Regex(regexPattern, options, TimeSpan.FromSeconds(2));
            var lines = rendered.Split('\n');
            var lineCount = lines.Length;
            if (lineCount > 0 && lines[^1].Length == 0)
            {
                lineCount--;
            }

            matches = new List<GrepMatch>();
            var lastEmitted = 0;
            for (var i = 0; i < lineCount && matches.Count < maxResults; i++)
            {
                var line = TrimCarriageReturn(lines[i]);
                if (!matcher.IsMatch(line))
                {
                    continue;
                }

                var start = Math.Max(0, i - contextLines);
                var end = Math.Min(lineCount - 1, i + contextLines);
                for (var k = start; k <= end && matches.Count < maxResults; k++)
                {
                    var lineNumber = k + 1;
                    if (lineNumber <= lastEmitted)
                    {
                        continue;
                    }

                    matches.Add(new GrepMatch(rawPath, lineNumber, TrimCarriageReturn(lines[k])));
                    lastEmitted = lineNumber;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            return ToolArguments.Error($"Grep failed: {ex.Message}");
        }

        if (matches.Count == 0)
        {
            return new ToolResult("No matches found.", IsError: false, Kind: "search");
        }

        var truncated = matches.Count > limit;
        var shown = truncated ? limit : matches.Count;
        var builder = new StringBuilder();
        for (var i = 0; i < shown; i++)
        {
            var match = matches[i];
            if (i > 0)
            {
                builder.Append('\n');
            }

            builder.Append(match.Path)
                .Append(':')
                .Append(match.LineNumber)
                .Append(": ")
                .Append(match.Line);
        }

        if (truncated)
        {
            builder.Append("\n[Showing first ")
                .Append(shown)
                .Append(" matches. Increase 'limit' to see more.]");
        }

        return new ToolResult(builder.ToString(), IsError: false, Kind: "search");
    }

    private string ResolveSessionRoot(ToolInvocation invocation)
    {
        if (!string.IsNullOrWhiteSpace(_sessionRoot))
        {
            return _sessionRoot!;
        }

        if (!string.IsNullOrWhiteSpace(invocation.LogsDirectory))
        {
            try
            {
                var logs = Path.GetFullPath(invocation.LogsDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var sessionDirectory = Path.GetDirectoryName(logs);
                if (!string.IsNullOrEmpty(sessionDirectory))
                {
                    var root = Path.GetDirectoryName(sessionDirectory);
                    if (!string.IsNullOrEmpty(root))
                    {
                        return root;
                    }
                }
            }
            catch (Exception)
            {
                // Fall through to the configured/default session root.
            }
        }

        return SessionStore.ResolveRoot(null);
    }

    private static string TrimCarriageReturn(string line) =>
        line.Length > 0 && line[^1] == '\r' ? line[..^1] : line;
}
