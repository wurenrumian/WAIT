using System.Text.Json;
using Wait.Cli.Providers;

namespace Wait.Cli.Tools;

public sealed record ToolLocation(string Path, int? Line = null);

/// <summary>Full-file before/after content for an edit; <paramref name="OldText"/> is null for a new file.</summary>
public sealed record ToolDiff(string Path, string? OldText, string NewText);

public sealed record ToolResult(
    string Output,
    bool IsError = false,
    IReadOnlyList<ImagePart>? Images = null,
    string? Title = null,
    string? Kind = null,
    IReadOnlyList<ToolLocation>? Locations = null,
    JsonElement? RawOutput = null,
    IReadOnlyList<ToolDiff>? Diffs = null);

public sealed class ToolInvocation
{
    public required string CallId { get; init; }
    public required JsonElement Arguments { get; init; }
    public required string SessionId { get; init; }
    public required string Cwd { get; init; }
    public required string LogsDirectory { get; init; }

    /// <summary>
    /// Optional hook for code-mode tools to invoke another (MCP) tool through the normal
    /// runtime path (permission check, ACP events, output truncation). Arguments: full tool
    /// name ("&lt;server&gt;/&lt;tool&gt;"), arguments JSON, cancellation token.
    /// </summary>
    public Func<string, string, CancellationToken, Task<ToolResult>>? SubToolCaller { get; init; }
}

/// <summary>Optional tool capability: compute edit diffs without touching disk, for ACP previews.</summary>
public interface IToolDiffPreview
{
    IReadOnlyList<ToolDiff>? PreviewDiffs(JsonElement arguments, string cwd);
}

public interface ITool
{
    string Name { get; }
    string Description { get; }

    /// <summary>JSON Schema object describing the tool arguments.</summary>
    string ParametersJsonSchema { get; }

    /// <summary>Permission action: "read" | "edit" | "shell" | "mcp".</summary>
    string PermissionAction { get; }

    /// <summary>Resource string evaluated by PermissionEngine (path, command, "server/tool").</summary>
    string PermissionResource(JsonElement arguments, string cwd);

    Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct);
}

public sealed class ToolRegistry
{
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);

    public void Register(ITool tool) => _tools[tool.Name] = tool;

    public void RegisterIfAbsent(ITool tool) => _tools.TryAdd(tool.Name, tool);

    public bool TryGet(string name, out ITool tool) => _tools.TryGetValue(name, out tool!);

    public IReadOnlyList<ITool> All => _tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();

    public IReadOnlyList<ToolSpec> ToSpecs() =>
        _tools.Values
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new ToolSpec(t.Name, t.Description, t.ParametersJsonSchema))
            .ToList();
}
