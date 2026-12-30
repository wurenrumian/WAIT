using System.Buffers;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Tools.Builtin;

namespace Wait.Cli.Tools.CodeMode;

/// <summary>
/// Searches the registered MCP tools by keyword and returns compact signatures so the model can
/// discover MCP tools without paying for every full schema in the request.
/// </summary>
public sealed class McpSearchTool : ITool
{
    private const int MaxResults = 30;
    private readonly ToolRegistry _registry;

    public McpSearchTool(ToolRegistry registry)
    {
        _registry = registry;
    }

    public string Name => "mcp_search";

    public string Description =>
        "Search MCP tools by keywords against server name, tool name and description. Returns matching tool names, descriptions and compact input schemas. Empty query lists all MCP tools.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"query":{"type":"string","description":"Keywords to match (case-insensitive; all words must match; empty returns all MCP tools)"},"server":{"type":"string","description":"Optional MCP server name filter"}},"required":["query"]}""";

    public string PermissionAction => "read";

    public string PermissionResource(JsonElement arguments, string cwd) =>
        ToolArguments.TryReadString(arguments, "query");

    public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        const string Kind = "search";
        var args = invocation.Arguments;
        if (!ToolArguments.IsObject(args))
        {
            return Task.FromResult(new ToolResult("Arguments must be a JSON object.", IsError: true, Kind: Kind));
        }

        if (!ToolArguments.TryGetOptionalString(args, "query", out var query, out var queryError))
        {
            return Task.FromResult(new ToolResult(queryError, IsError: true, Kind: Kind));
        }

        if (!ToolArguments.TryGetOptionalString(args, "server", out var server, out var serverError))
        {
            return Task.FromResult(new ToolResult(serverError, IsError: true, Kind: Kind));
        }

        var terms = (query ?? string.Empty).Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var matches = new List<ITool>();
        var totalMatches = 0;
        foreach (var tool in _registry.All)
        {
            if (tool.PermissionAction != "mcp")
            {
                continue;
            }

            var slash = tool.Name.IndexOf('/');
            if (slash <= 0 || slash == tool.Name.Length - 1)
            {
                continue;
            }

            var serverName = tool.Name[..slash];
            if (!string.IsNullOrEmpty(server) &&
                !string.Equals(serverName, server, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var haystack = $"{serverName} {tool.Name[(slash + 1)..]} {tool.Description}";
            var matched = true;
            foreach (var term in terms)
            {
                if (!haystack.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    matched = false;
                    break;
                }
            }

            if (!matched)
            {
                continue;
            }

            totalMatches++;
            if (matches.Count < MaxResults)
            {
                matches.Add(tool);
            }
        }

        if (totalMatches == 0)
        {
            return Task.FromResult(new ToolResult("No matching MCP tools.", Kind: Kind));
        }

        var sb = new StringBuilder();
        foreach (var tool in matches)
        {
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(tool.Name);
            var description = CollapseWhitespace(tool.Description);
            if (description.Length > 0)
            {
                sb.Append("\n  ").Append(description);
            }

            sb.Append("\n  schema: ").Append(CompactSchema(tool.ParametersJsonSchema));
        }

        if (totalMatches > matches.Count)
        {
            sb.Append("\n... (showing ").Append(matches.Count).Append(" of ").Append(totalMatches)
                .Append(" matching MCP tools; refine the query or specify a server)");
        }

        return Task.FromResult(new ToolResult(sb.ToString(), Kind: Kind));
    }

    private static string CollapseWhitespace(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        var inWhitespace = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                inWhitespace = true;
                continue;
            }

            if (inWhitespace && sb.Length > 0)
            {
                sb.Append(' ');
            }

            inWhitespace = false;
            sb.Append(c);
        }

        return sb.ToString();
    }

    private static string CompactSchema(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "{}";
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                doc.RootElement.WriteTo(writer);
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (JsonException)
        {
            return CollapseWhitespace(json);
        }
    }
}

/// <summary>
/// Executes a JavaScript snippet in <see cref="ICodeEngine"/> with bindings to every registered
/// MCP tool. Each MCP call goes back through the session runtime so permissions are enforced and
/// ACP tool events are emitted.
/// </summary>
public sealed class CodeExecuteTool : ITool
{
    private const string PermissionResourceValue = "code_execute";
    private readonly ToolRegistry _registry;
    private readonly ICodeEngine _engine;
    private readonly CodeModeConfig _config;

    public CodeExecuteTool(ToolRegistry registry, ICodeEngine engine, CodeModeConfig config)
    {
        _registry = registry;
        _engine = engine;
        _config = config;
    }

    public string Name => "code_execute";

    public string Description =>
        "Run synchronous JavaScript in a sandboxed interpreter. MCP tools are available as mcp.<server>.<tool>(args) or mcp[\"server\"][\"tool\"](args); calls block and return the tool output as a string, so do not use await. console.log(...) output is returned; thrown errors fail the call.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"code":{"type":"string","description":"JavaScript source to execute synchronously; call MCP tools as mcp.<server>.<tool>(args)"}},"required":["code"]}""";

    public string PermissionAction => "mcp";

    public string PermissionResource(JsonElement arguments, string cwd) => PermissionResourceValue;

    public async Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        const string Kind = "execute";
        var args = invocation.Arguments;
        if (!ToolArguments.IsObject(args))
        {
            return new ToolResult("Arguments must be a JSON object.", IsError: true, Kind: Kind);
        }

        if (!ToolArguments.TryGetRequiredString(args, "code", out var code, out var codeError))
        {
            return new ToolResult(codeError, IsError: true, Kind: Kind);
        }

        var bindings = BuildBindings(invocation);
        var limits = CodeExecutionLimits.FromConfig(_config);

        CodeExecutionResult result;
        try
        {
            result = await _engine.ExecuteAsync(code, bindings, limits, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ToolResult($"code_execute failed: {ex.Message}", IsError: true, Kind: Kind);
        }

        var errorText = result.Error;
        if (string.IsNullOrEmpty(errorText) && result.TimedOut)
        {
            errorText = "Execution timed out.";
        }

        var maxTokens = _config.MaxOutputTokens > 0 ? _config.MaxOutputTokens : 4000;
        var maxChars = maxTokens * 4;
        var output = result.Output ?? string.Empty;
        var truncated = output.Length > maxChars;
        if (truncated)
        {
            output = TruncateAtBoundary(output, maxChars);
        }

        var sb = new StringBuilder(output);
        if (!string.IsNullOrEmpty(errorText))
        {
            sb.Append('\n').Append("[code error] ").Append(errorText);
        }

        if (truncated)
        {
            sb.Append('\n').Append("[Output truncated to ~").Append(maxTokens).Append(" tokens.]");
        }

        var isError = !string.IsNullOrEmpty(errorText) || result.TimedOut;
        return new ToolResult(sb.ToString(), IsError: isError, Kind: Kind);
    }

    private Dictionary<string, IReadOnlyList<CodeToolBinding>> BuildBindings(ToolInvocation invocation)
    {
        var byServer = new Dictionary<string, List<CodeToolBinding>>(StringComparer.Ordinal);
        foreach (var tool in _registry.All)
        {
            if (tool.PermissionAction != "mcp")
            {
                continue;
            }

            var slash = tool.Name.IndexOf('/');
            if (slash <= 0 || slash == tool.Name.Length - 1)
            {
                continue;
            }

            var server = tool.Name[..slash];
            var toolName = tool.Name[(slash + 1)..];
            var fullName = tool.Name;
            if (!byServer.TryGetValue(server, out var list))
            {
                list = [];
                byServer[server] = list;
            }

            list.Add(new CodeToolBinding(
                server,
                toolName,
                tool.ParametersJsonSchema,
                (argsJson, subCt) => InvokeSubToolAsync(invocation, fullName, argsJson, subCt)));
        }

        var result = new Dictionary<string, IReadOnlyList<CodeToolBinding>>(byServer.Count, StringComparer.Ordinal);
        foreach (var (server, list) in byServer)
        {
            result[server] = list;
        }

        return result;
    }

    private static async Task<ToolResult> InvokeSubToolAsync(
        ToolInvocation invocation,
        string fullName,
        string argsJson,
        CancellationToken ct)
    {
        var caller = invocation.SubToolCaller;
        if (caller is null)
        {
            return new ToolResult(
                $"MCP tool '{fullName}' is unavailable: code-mode sub-tool calls require an active session runtime.",
                IsError: true);
        }

        try
        {
            return await caller(fullName, argsJson, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ToolResult($"MCP tool '{fullName}' failed: {ex.Message}", IsError: true);
        }
    }

    private static string TruncateAtBoundary(string text, int maxChars)
    {
        if (maxChars <= 0)
        {
            return string.Empty;
        }

        if (maxChars < text.Length && char.IsHighSurrogate(text[maxChars - 1]))
        {
            maxChars--;
        }

        return text[..maxChars];
    }
}
