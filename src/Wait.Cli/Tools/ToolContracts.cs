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

/// <summary>OpenCode-compatible permission action names shared by tools and the permission engine.</summary>
public static class ToolActions
{
    public const string Read = "read";
    public const string Edit = "edit";
    public const string Glob = "glob";
    public const string Grep = "grep";
    public const string Shell = "shell";
    public const string WebFetch = "webfetch";
    public const string WebSearch = "websearch";
    public const string Execute = "execute";
    public const string Mcp = "mcp";
    public const string Compact = "compact";
    public const string Subagent = "subagent";
}

/// <summary>Non-blocking progress update reported by a running tool (stage/counters/tail line).</summary>
public readonly record struct ToolProgressUpdate(
    string Stage,
    int? Lines = null,
    long? Bytes = null,
    string? PreviewLine = null,
    double? Progress = null,
    double? Total = null);

/// <summary>
/// Call-level, non-blocking progress sink injected into long-running tools. Pipe callbacks may
/// only update bounded state; the session-side implementation coalesces and emits host updates.
/// </summary>
public interface IToolProgress
{
    /// <summary>True when the session opted into a redacted bounded tail preview.</summary>
    bool WantPreview { get; }

    void Report(ToolProgressUpdate update);
}

/// <summary>
/// Tools that validate arguments and perform their own per-item authorization (e.g. task checking
/// every delegated subagent role) before the pipeline transitions the card to running, writes
/// tool_execution_start, or starts foreground progress reporting.
/// </summary>
public interface IAuthorizableTool : ITool
{
    Task<(IToolPlan? Plan, ToolResult? Denial)> AuthorizeAsync(
        string callId,
        JsonElement arguments,
        string cwd,
        CancellationToken ct);
}

/// <summary>Compact tool arguments handed from the tool layer to the session runtime.</summary>
public sealed record CompactRequestArgs(
    string? Focus = null,
    IReadOnlyList<string>? Keep = null,
    string? ForNext = null,
    string? Notes = null);

/// <summary>Outcome of registering a compact request; <paramref name="Message"/> is the tool result text.</summary>
public sealed record CompactRequestResult(bool Ok, string Message);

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

    /// <summary>
    /// Registers an agent-initiated compaction request with the session. The session summarizes
    /// earlier turns before the next model step; the tool result only acknowledges the request.
    /// </summary>
    public Func<CompactRequestArgs, CompactRequestResult>? RequestCompact { get; init; }

    /// <summary>
    /// Immutable plan prepared during the permission preview; null for tools without planning.
    /// The pipeline passes the same instance to both the preview diff and the execution.
    /// </summary>
    public IToolPlan? Plan { get; init; }

    /// <summary>
    /// When true, <see cref="IPlannedTool"/> implementations must execute only the pre-approved
    /// <see cref="Plan"/> and must never rebuild a fresh plan against post-approval disk state.
    /// </summary>
    internal bool RequirePreparedPlan { get; init; }

    /// <summary>
    /// Optional per-entry predicate <c>(fullPath, isDirectory) -&gt; allow</c> used by sandboxed
    /// search tools (subagent <c>grep</c>/<c>glob</c>) to prune sensitive directories and drop
    /// entries whose <c>read</c> permission is not Allow.
    /// </summary>
    internal Func<string, bool, bool>? SearchPathFilter { get; init; }

    /// <summary>
    /// Optional non-blocking foreground progress receiver. Null when the host does not consume
    /// progress, so tools skip timers and tail buffers entirely.
    /// </summary>
    public IToolProgress? Progress { get; init; }
}

/// <summary>
/// Immutable plan for one tool invocation, built from the snapshot shown in the permission
/// preview and executed at most once. Plans are scoped to the active invocation only.
/// </summary>
public interface IToolPlan
{
    IReadOnlyList<ToolDiff>? Diffs { get; }

    Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct);
}

/// <summary>Tool that snapshots an immutable per-invocation plan before approval.</summary>
public interface IPlannedTool : ITool
{
    /// <summary>Returns the plan whose diffs are previewed, or null when the arguments are invalid.</summary>
    IToolPlan? PreparePlan(JsonElement arguments, string cwd);

    /// <summary>Prepares an immutable plan or returns an actionable error message before approval.</summary>
    bool TryPreparePlan(JsonElement arguments, string cwd, out IToolPlan? plan, out string errorMessage)
    {
        plan = PreparePlan(arguments, cwd);
        errorMessage = plan is null ? $"Failed to prepare plan for '{Name}'." : string.Empty;
        return plan is not null;
    }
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
    private readonly HashSet<string> _deferred = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();
    private IReadOnlyList<ITool>? _all;
    private IReadOnlyList<ITool>? _allTools;
    private IReadOnlyList<ToolSpec>? _specs;

    public void Register(ITool tool) => Add(tool, deferred: false);

    /// <summary>
    /// Registers a tool that stays callable (code-mode bindings, <see cref="TryGet"/>) but is
    /// omitted from the model's top-level tool list (<see cref="All"/>/<see cref="ToSpecs"/>).
    /// </summary>
    public void RegisterDeferred(ITool tool) => Add(tool, deferred: true);

    private void Add(ITool tool, bool deferred)
    {
        lock (_sync)
        {
            _tools[tool.Name] = tool;
            if (deferred)
            {
                _deferred.Add(tool.Name);
            }
            else
            {
                _deferred.Remove(tool.Name);
            }

            Invalidate();
        }
    }

    public void RegisterIfAbsent(ITool tool)
    {
        lock (_sync)
        {
            if (_tools.TryAdd(tool.Name, tool))
            {
                _deferred.Remove(tool.Name);
                Invalidate();
            }
        }
    }

    public bool Remove(string name)
    {
        lock (_sync)
        {
            if (!_tools.Remove(name))
            {
                return false;
            }

            _deferred.Remove(name);
            Invalidate();
            return true;
        }
    }

    public bool TryGet(string name, out ITool tool)
    {
        lock (_sync)
        {
            return _tools.TryGetValue(name, out tool!);
        }
    }

    /// <summary>Looks up a tool declared to the model (excludes deferred tools; tool is null on a miss).</summary>
    public bool TryGetVisible(string name, out ITool tool)
    {
        lock (_sync)
        {
            if (_tools.TryGetValue(name, out var found) && !_deferred.Contains(found.Name))
            {
                tool = found;
                return true;
            }
        }

        tool = null!;
        return false;
    }

    public bool IsDeferred(string name)
    {
        lock (_sync)
        {
            return _deferred.Contains(name);
        }
    }

    /// <summary>Top-level tools declared to the model (deferred tools excluded), sorted by name.</summary>
    public IReadOnlyList<ITool> All
    {
        get
        {
            lock (_sync)
            {
                return _all ??= _tools.Values
                    .Where(t => !_deferred.Contains(t.Name))
                    .OrderBy(t => t.Name, StringComparer.Ordinal)
                    .ToList();
            }
        }
    }

    /// <summary>Every registered tool, including deferred ones (code-mode discovery and sub-tool calls).</summary>
    public IReadOnlyList<ITool> AllTools
    {
        get
        {
            lock (_sync)
            {
                return _allTools ??= _tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
            }
        }
    }

    public IReadOnlyList<ToolSpec> ToSpecs()
    {
        lock (_sync)
        {
            return _specs ??= _tools.Values
                .Where(t => !_deferred.Contains(t.Name))
                .OrderBy(t => t.Name, StringComparer.Ordinal)
                .Select(t => new ToolSpec(t.Name, t.Description, t.ParametersJsonSchema))
                .ToList();
        }
    }

    private void Invalidate()
    {
        _all = null;
        _allTools = null;
        _specs = null;
    }
}
