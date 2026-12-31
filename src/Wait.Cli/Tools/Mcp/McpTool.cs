using System.Text.Json;

namespace Wait.Cli.Tools.Mcp;

/// <summary>Marker for tools proxied from an MCP server (used by code-mode discovery/bindings).</summary>
public interface IMcpTool : ITool
{
    string ServerName { get; }
    string ToolName { get; }

    /// <summary>Whitespace-minified input schema for compact discovery output (cached by concrete tools).</summary>
    string CompactSchema => McpJson.CompactSchema(ParametersJsonSchema);
}

internal sealed class McpTool : IMcpTool
{
    private readonly McpServerRuntime _runtime;
    private readonly McpToolDescriptor _descriptor;

    public McpTool(McpServerRuntime runtime, McpToolDescriptor descriptor)
    {
        _runtime = runtime;
        _descriptor = descriptor;
        ServerName = runtime.Spec.Name;
        ToolName = descriptor.Name;
        Name = $"{ServerName}/{ToolName}";
        PermissionAction = BuildPermissionAction(ServerName, ToolName);
        CompactSchema = McpJson.CompactSchema(descriptor.InputSchemaJson);
    }

    public string Name { get; }

    public string ServerName { get; }

    public string ToolName { get; }

    public string Description => _descriptor.Description;

    public string ParametersJsonSchema => _descriptor.InputSchemaJson;

    public string CompactSchema { get; }

    public string PermissionAction { get; }

    public string PermissionResource(JsonElement arguments, string cwd) => "*";

    /// <summary>
    /// OpenCode v2 MCP permission action: &lt;server&gt;_&lt;tool&gt; with every character
    /// outside [A-Za-z0-9_-] replaced by '_' (dash and underscore are preserved).
    /// </summary>
    public static string BuildPermissionAction(string server, string tool) =>
        SanitizeActionPart(server) + "_" + SanitizeActionPart(tool);

    private static string SanitizeActionPart(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        char[]? chars = null;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (IsSafeActionChar(c))
            {
                if (chars is not null)
                {
                    chars[i] = c;
                }

                continue;
            }

            if (chars is null)
            {
                chars = value.ToCharArray();
            }

            chars[i] = '_';
        }

        return chars is null ? value : new string(chars);
    }

    private static bool IsSafeActionChar(char c) =>
        (c >= 'A' && c <= 'Z') ||
        (c >= 'a' && c <= 'z') ||
        (c >= '0' && c <= '9') ||
        c == '_' ||
        c == '-';

    public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) =>
        _runtime.ExecuteToolAsync(_descriptor.Name, invocation.Arguments, ct);
}
