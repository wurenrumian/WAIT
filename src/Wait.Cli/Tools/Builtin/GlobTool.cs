using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wait.Cli.Config;
using Wait.Cli.Platform;

namespace Wait.Cli.Tools.Builtin;

public sealed class GlobTool : ITool
{
    private const int MaxLocations = 20;
    private readonly ISearchEngine _searchEngine;
    private readonly WaitConfig _config;

    public GlobTool(ISearchEngine searchEngine, WaitConfig config)
    {
        _searchEngine = searchEngine;
        _config = config;
    }

    public string Name => "glob";

    public string Description =>
        "Find files and directories by glob pattern under the working directory. Supports **, *, ?, and {a,b}.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"pattern":{"type":"string","description":"Glob pattern, e.g. **/*.cs"},"path":{"type":"string","description":"Root directory (defaults to cwd)"},"hidden":{"type":"boolean","default":false,"description":"Include hidden files and directories (default false)"},"limit":{"type":"integer","minimum":1,"default":100,"description":"Maximum matches to return (default 100)"}},"required":["pattern"]}""";

    public string PermissionAction => ToolActions.Glob;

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

        if (string.IsNullOrWhiteSpace(pattern))
        {
            return Task.FromResult(ToolArguments.Error("Argument 'pattern' must not be empty."));
        }

        if (!ToolArguments.TryGetOptionalString(args, "path", out var rawPath, out error) ||
            !ToolArguments.TryGetOptionalBool(args, "hidden", out var hiddenOpt, out error) ||
            !ToolArguments.TryGetOptionalInt(args, "limit", out var limitOpt, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        var defaultLimit = _config.ToolOutput?.GlobLimit ?? 100;
        if (defaultLimit <= 0)
        {
            defaultLimit = 100;
        }

        var limit = limitOpt ?? defaultLimit;
        if (limit < 1)
        {
            return Task.FromResult(ToolArguments.Error("Argument 'limit' must be >= 1."));
        }

        if (!ToolArguments.TryResolveSearchRoot(invocation.Cwd, rawPath, out var root, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        if (!Directory.Exists(root))
        {
            return Task.FromResult(ToolArguments.Error($"Directory not found: {rawPath ?? root}"));
        }

        var maxResults = limit == int.MaxValue ? limit : limit + 1;
        IReadOnlyList<string> matches;
        try
        {
            if (_searchEngine is ManagedSearchEngine && invocation.SearchPathFilter is not null)
            {
                matches = ManagedSearchEngine.GlobFiltered(root, pattern, maxResults, hiddenOpt ?? false, invocation.SearchPathFilter, ct);
            }
            else
            {
                matches = _searchEngine.Glob(root, pattern, maxResults, hiddenOpt ?? false, ct);
                if (invocation.SearchPathFilter is not null && matches.Count > 0)
                {
                    var filtered = new List<string>(matches.Count);
                    foreach (var match in matches)
                    {
                        var full = Path.GetFullPath(Path.Combine(root, match.Replace('/', Path.DirectorySeparatorChar)));
                        if (invocation.SearchPathFilter(full, Directory.Exists(full)))
                        {
                            filtered.Add(match);
                        }
                    }

                    matches = filtered;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException or IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(ToolArguments.Error($"Glob failed: {ex.Message}"));
        }

        if (matches.Count == 0)
        {
            return Task.FromResult(new ToolResult("No files matched.", IsError: false, Kind: "search"));
        }

        var truncated = matches.Count > limit;
        var shown = truncated ? limit : matches.Count;
        var builder = new StringBuilder();
        for (var i = 0; i < shown; i++)
        {
            if (i > 0)
            {
                builder.Append('\n');
            }

            builder.Append(matches[i]);
        }

        if (truncated)
        {
            builder.Append("\n(showing first ")
                .Append(shown)
                .Append(" matches; increase 'limit' to see more)");
        }
        else
        {
            builder.Append("\n(").Append(shown).Append(" matches)");
        }

        var locations = new List<ToolLocation>(Math.Min(shown, MaxLocations));
        for (var i = 0; i < shown && i < MaxLocations; i++)
        {
            var full = Path.GetFullPath(Path.Combine(root, matches[i].Replace('/', Path.DirectorySeparatorChar)));
            locations.Add(new ToolLocation(full));
        }

        return Task.FromResult(new ToolResult(
            builder.ToString(),
            IsError: false,
            Kind: "search",
            Locations: locations));
    }
}
