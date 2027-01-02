namespace Wait.Cli.Tools;

/// <summary>
/// ACP tool-call kinds (read/edit/execute/search/fetch/other) shared by ACP tool updates and
/// session tool-call statistics so both surfaces classify tools identically.
/// </summary>
public static class ToolKinds
{
    public const string Read = "read";
    public const string Edit = "edit";
    public const string Execute = "execute";
    public const string Search = "search";
    public const string Fetch = "fetch";
    public const string Other = "other";

    /// <summary>Maps an OpenCode permission action (e.g. <c>shell</c>, <c>webfetch</c>) to its ACP kind.</summary>
    public static string FromPermissionAction(string? action) => action switch
    {
        ToolActions.Read => Read,
        ToolActions.Edit => Edit,
        ToolActions.Shell or ToolActions.Execute => Execute,
        ToolActions.WebFetch => Fetch,
        ToolActions.WebSearch or ToolActions.Glob or ToolActions.Grep => Search,
        _ => Other,
    };

    /// <summary>Maps a recorded tool name to its ACP kind; unknown and MCP tool names fall back to <c>other</c>.</summary>
    public static string FromToolName(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "read" or "mcp_search" => Read,
        "edit" or "write" => Edit,
        "shell" or "code_execute" => Execute,
        "glob" or "grep" or "websearch" => Search,
        "webfetch" => Fetch,
        _ => Other,
    };
}
