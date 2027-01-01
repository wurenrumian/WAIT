using Wait.Cli.Config;
using Wait.Cli.Context;

namespace Wait.Cli.Tools.Mcp;

/// <summary>Per-server tool count and estimated top-level spec tokens (name + description + schema).</summary>
public sealed record McpServerToolLoad(int ToolCount, long SchemaTokens)
{
    public static McpServerToolLoad FromDescriptors(IReadOnlyList<McpToolDescriptor> tools)
    {
        long tokens = 0;
        foreach (var tool in tools)
        {
            tokens += TokenEstimator.Estimate(tool.Name)
                + TokenEstimator.Estimate(tool.Description)
                + TokenEstimator.Estimate(tool.InputSchemaJson);
        }

        return new McpServerToolLoad(tools.Count, tokens);
    }
}

/// <summary>
/// Exposure policy for MCP tools, aligned with omp (namespace folding above ~12 tools) and
/// OpenCode Code Mode: oversized servers stop registering every tool at the top level and stay
/// reachable only through <c>mcp_search</c> + <c>code_execute</c>.
/// </summary>
public static class McpToolExposure
{
    /// <summary>Whether <c>mcp_search</c>/<c>code_execute</c> should be registered for this session.</summary>
    public static bool ShouldExposeCodeModeTools(CodeModeConfig? codeMode, int deferredToolCount) =>
        codeMode?.Enabled == true || (codeMode?.Enabled is null && deferredToolCount > 0);

    /// <summary>
    /// Decides per server (in caller-given, deterministic order) whether its tools are deferred.
    /// Deferred when the server exceeds the per-server tool limit, or when its spec tokens would
    /// push the cumulative direct MCP spec tokens past the budget. Disabled code-mode
    /// (<c>enabled: false</c>) makes no deferral at all because no code-mode tool can reach them.
    /// </summary>
    public static bool[] Plan(CodeModeConfig? codeMode, IReadOnlyList<McpServerToolLoad> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);
        var deferred = new bool[servers.Count];
        if (codeMode?.Enabled == false)
        {
            return deferred;
        }

        var maxTools = codeMode?.MaxDirectToolsPerServer ?? CodeModeConfig.DefaultMaxDirectToolsPerServer;
        var maxTokens = codeMode?.MaxDirectSchemaTokens ?? CodeModeConfig.DefaultMaxDirectSchemaTokens;
        long directTokens = 0;
        for (var i = 0; i < servers.Count; i++)
        {
            var load = servers[i];
            var overTools = maxTools > 0 && load.ToolCount > maxTools;
            var overTokens = maxTokens > 0 && directTokens + load.SchemaTokens > maxTokens;
            if (overTools || overTokens)
            {
                deferred[i] = true;
                continue;
            }

            directTokens += load.SchemaTokens;
        }

        return deferred;
    }
}
