using System.Text;
using Wait.Cli.Config;

namespace Wait.Cli.Tools.Mcp;

/// <summary>Protocol-neutral per-session MCP server override passed into the runtime.</summary>
public sealed record SessionMcpServerConfig(
    string Name,
    string? Type = null,
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    string? Url = null,
    IReadOnlyDictionary<string, string>? Env = null,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>Normalized MCP server definition after merging config / session / omp compat sources.</summary>
public sealed record McpServerSpec(
    string Name,
    bool IsRemote,
    string? Url,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyDictionary<string, string> Headers,
    int TimeoutMs,
    int StartupTimeoutMs = 0,
    string? Cwd = null,
    int CatalogTimeoutMs = 0)
{
    /// <summary>Startup/connect timeout; falls back to <see cref="TimeoutMs"/> when unset.</summary>
    public int EffectiveStartupTimeoutMs => StartupTimeoutMs > 0 ? StartupTimeoutMs : TimeoutMs;

    /// <summary>Catalog (tools/list) timeout; falls back to the execution timeout when unset.</summary>
    public int EffectiveCatalogTimeoutMs => CatalogTimeoutMs > 0 ? CatalogTimeoutMs : TimeoutMs;
}

/// <summary>
/// Merges MCP server sources (high to low priority, de-duplicated by name):
/// config.mcp.servers &gt; ACP session/new mcpServers &gt; omp compat mcp.json.
/// Disabled entries are skipped and shadow lower-priority entries with the same name.
/// </summary>
public static class McpServerConfigResolver
{
    public const int DefaultTimeoutMs = 30000;

    private static readonly IReadOnlyDictionary<string, string> EmptyMap =
        new Dictionary<string, string>(StringComparer.Ordinal);

    public static IReadOnlyList<McpServerSpec> Resolve(
        WaitConfig config,
        OmpCompatSnapshot? compat,
        IReadOnlyList<SessionMcpServerConfig>? sessionServers)
    {
        ArgumentNullException.ThrowIfNull(config);

        var defaultStartup = config.Mcp?.Timeout?.Startup is > 0 ? config.Mcp.Timeout.Startup.Value : DefaultTimeoutMs;
        var defaultExecution = config.Mcp?.Timeout?.Execution is > 0 ? config.Mcp.Timeout.Execution.Value : DefaultTimeoutMs;
        var defaultCatalog = config.Mcp?.Timeout?.Catalog is > 0 ? config.Mcp.Timeout.Catalog.Value : defaultExecution;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<McpServerSpec>();

        if (config.Mcp?.Servers is { Count: > 0 } configServers)
        {
            foreach (var (name, server) in configServers)
            {
                if (string.IsNullOrWhiteSpace(name) || server is null)
                {
                    continue;
                }

                if (!seen.Add(name))
                {
                    continue;
                }

                if (server.IsDisabled)
                {
                    continue;
                }

                var argv = new List<string>();
                foreach (var part in server.FullCommand())
                {
                    argv.Add(Interpolate(part));
                }

                result.Add(new McpServerSpec(
                    name,
                    server.IsRemote,
                    server.Url is null ? null : Interpolate(server.Url),
                    argv,
                    InterpolateMap(server.Environment),
                    InterpolateMap(server.Headers),
                    server.ResolveExecutionTimeout(defaultExecution),
                    server.ResolveStartupTimeout(defaultStartup),
                    server.Cwd is null ? null : Interpolate(server.Cwd),
                    server.ResolveCatalogTimeout(defaultCatalog)));
            }
        }

        if (sessionServers is { Count: > 0 })
        {
            foreach (var server in sessionServers)
            {
                if (server is null || string.IsNullOrWhiteSpace(server.Name))
                {
                    continue;
                }

                if (!seen.Add(server.Name))
                {
                    continue;
                }

                var argv = new List<string>();
                if (!string.IsNullOrWhiteSpace(server.Command))
                {
                    argv.Add(Interpolate(server.Command));
                }

                if (server.Args is { Count: > 0 })
                {
                    foreach (var arg in server.Args)
                    {
                        argv.Add(Interpolate(arg));
                    }
                }

                result.Add(new McpServerSpec(
                    server.Name,
                    IsRemoteType(server.Type, server.Url),
                    server.Url is null ? null : Interpolate(server.Url),
                    argv,
                    InterpolateMap(server.Env),
                    InterpolateMap(server.Headers),
                    defaultExecution,
                    defaultStartup,
                    Cwd: null,
                    CatalogTimeoutMs: defaultCatalog));
            }
        }

        if (compat?.McpServers is { Count: > 0 } compatServers)
        {
            foreach (var (name, entry) in compatServers)
            {
                if (string.IsNullOrWhiteSpace(name) || entry is null)
                {
                    continue;
                }

                if (!seen.Add(name))
                {
                    continue;
                }

                if (entry.Disabled == true)
                {
                    continue;
                }

                var argv = new List<string>();
                if (!string.IsNullOrWhiteSpace(entry.Command))
                {
                    argv.Add(Interpolate(entry.Command));
                }

                if (entry.Args is { Count: > 0 })
                {
                    foreach (var arg in entry.Args)
                    {
                        argv.Add(Interpolate(arg));
                    }
                }

                result.Add(new McpServerSpec(
                    name,
                    IsRemoteType(entry.Type, entry.Url),
                    entry.Url is null ? null : Interpolate(entry.Url),
                    argv,
                    InterpolateMap(entry.Env),
                    InterpolateMap(entry.Headers),
                    defaultExecution,
                    defaultStartup,
                    Cwd: null,
                    CatalogTimeoutMs: defaultCatalog));
            }
        }

        return result;
    }

    private static bool IsRemoteType(string? type, string? url)
    {
        if (string.Equals(type, "remote", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "http", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(type))
        {
            return !string.IsNullOrWhiteSpace(url);
        }

        return false;
    }

    private static IReadOnlyDictionary<string, string> InterpolateMap(IReadOnlyDictionary<string, string>? source)
    {
        if (source is null || source.Count == 0)
        {
            return EmptyMap;
        }

        var result = new Dictionary<string, string>(source.Count, StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            result[key] = Interpolate(value);
        }

        return result;
    }

    private static string Interpolate(string input)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains("{env:", StringComparison.Ordinal))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        var index = 0;
        while (index < input.Length)
        {
            var start = input.IndexOf("{env:", index, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(input, index, input.Length - index);
                break;
            }

            sb.Append(input, index, start - index);
            var end = input.IndexOf('}', start + 5);
            if (end < 0)
            {
                sb.Append(input, start, input.Length - start);
                break;
            }

            var name = input.AsSpan(start + 5, end - start - 5).Trim().ToString();
            if (name.Length == 0)
            {
                sb.Append("{env:}");
            }
            else
            {
                sb.Append(Environment.GetEnvironmentVariable(name) ?? string.Empty);
            }

            index = end + 1;
        }

        return sb.ToString();
    }
}
