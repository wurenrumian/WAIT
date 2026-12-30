using System.Text;
using System.Text.Json;
using Wait.Cli.Platform;

namespace Wait.Cli.Tools.Builtin;

public sealed class GlobTool : ITool
{
    private const int MaxLocations = 20;
    private readonly ISearchEngine _searchEngine;

    public GlobTool(ISearchEngine searchEngine)
    {
        _searchEngine = searchEngine;
    }

    public string Name => "glob";

    public string Description =>
        "Find files and directories by glob pattern under the working directory. Supports **, *, ?, and {a,b}.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"pattern":{"type":"string","description":"Glob pattern, e.g. **/*.cs"},"path":{"type":"string","description":"Root directory (defaults to cwd)"}},"required":["pattern"]}""";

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

        if (string.IsNullOrWhiteSpace(pattern))
        {
            return Task.FromResult(ToolArguments.Error("Argument 'pattern' must not be empty."));
        }

        if (!ToolArguments.TryGetOptionalString(args, "path", out var rawPath, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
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

        IReadOnlyList<string> matches;
        try
        {
            matches = _searchEngine.Glob(root, pattern);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(ToolArguments.Error($"Glob failed: {ex.Message}"));
        }

        if (matches.Count == 0)
        {
            return Task.FromResult(new ToolResult("No files matched.", IsError: false, Kind: "search"));
        }

        var builder = new StringBuilder();
        for (var i = 0; i < matches.Count; i++)
        {
            if (i > 0)
            {
                builder.Append('\n');
            }

            builder.Append(matches[i]);
        }

        builder.Append("\n(").Append(matches.Count).Append(" matches)");

        var locations = new List<ToolLocation>(Math.Min(matches.Count, MaxLocations));
        for (var i = 0; i < matches.Count && i < MaxLocations; i++)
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
