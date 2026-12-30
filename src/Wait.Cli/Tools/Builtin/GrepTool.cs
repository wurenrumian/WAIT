using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wait.Cli.Config;
using Wait.Cli.Platform;

namespace Wait.Cli.Tools.Builtin;

public sealed class GrepTool : ITool
{
    private readonly ISearchEngine _searchEngine;
    private readonly WaitConfig _config;

    public GrepTool(ISearchEngine searchEngine, WaitConfig config)
    {
        _searchEngine = searchEngine;
        _config = config;
    }

    public string Name => "grep";

    public string Description =>
        "Search file contents under the working directory by literal text or regex, with optional glob include filter and context lines.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"pattern":{"type":"string","description":"Text or regex pattern"},"path":{"type":"string","description":"Root directory (defaults to cwd)"},"include":{"type":"string","description":"Glob filter for file paths, e.g. *.cs"},"regex":{"type":"boolean","description":"Treat pattern as a regular expression"},"case_sensitive":{"type":"boolean","description":"Case-sensitive matching (default true)"},"context":{"type":"integer","minimum":0,"description":"Lines of context before and after each match"}},"required":["pattern"]}""";

    public string PermissionAction => "read";

    public string PermissionResource(JsonElement arguments, string cwd)
    {
        if (arguments.ValueKind == JsonValueKind.Object &&
            arguments.TryGetProperty("path", out var path) &&
            path.ValueKind == JsonValueKind.String &&
            !string.IsNullOrEmpty(path.GetString()))
        {
            return path.GetString()!;
        }

        return ToolArguments.TryReadString(arguments, "pattern");
    }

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
            !ToolArguments.TryGetOptionalString(args, "include", out var include, out error) ||
            !ToolArguments.TryGetOptionalBool(args, "regex", out var regexOpt, out error) ||
            !ToolArguments.TryGetOptionalBool(args, "case_sensitive", out var caseSensitiveOpt, out error) ||
            !ToolArguments.TryGetOptionalInt(args, "context", out var contextOpt, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        var context = contextOpt ?? 0;
        if (context < 0)
        {
            return Task.FromResult(ToolArguments.Error("Argument 'context' must be >= 0."));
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

        if (!Directory.Exists(root))
        {
            return Task.FromResult(ToolArguments.Error($"Directory not found: {rawPath ?? root}"));
        }

        var limit = _config.ToolOutput?.GrepLimit ?? 300;
        if (limit <= 0)
        {
            limit = 300;
        }

        IReadOnlyList<GrepMatch> matches;
        try
        {
            matches = _searchEngine.Grep(
                root,
                pattern,
                include,
                regexOpt ?? false,
                caseSensitiveOpt ?? true,
                context,
                limit);
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException or IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(ToolArguments.Error($"Grep failed: {ex.Message}"));
        }

        if (matches.Count == 0)
        {
            return Task.FromResult(new ToolResult("No matches found.", IsError: false, Kind: "search"));
        }

        var builder = new StringBuilder();
        for (var i = 0; i < matches.Count; i++)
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

        return Task.FromResult(new ToolResult(builder.ToString(), IsError: false, Kind: "search"));
    }
}
