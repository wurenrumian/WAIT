namespace Wait.Cli.Config;

/// <summary>Shape of ~/.omp/agent/mcp.json (read-only compat input).</summary>
public sealed record OmpMcpFile(
    Dictionary<string, OmpMcpEntry>? McpServers = null);

public sealed record OmpMcpEntry(
    string? Type = null,
    string? Url = null,
    string? Command = null,
    List<string>? Args = null,
    Dictionary<string, string>? Env = null,
    Dictionary<string, string>? Headers = null,
    bool? Disabled = null);
