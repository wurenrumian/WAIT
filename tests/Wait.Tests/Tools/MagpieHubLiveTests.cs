using System.Text.Json;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Tools;

/// <summary>
/// Opt-in live check against a running Magpie gateway hub. Set <c>WAIT_LIVE_MAGPIE_HUB=1</c>
/// (optionally <c>WAIT_LIVE_MAGPIE_HUB_URL</c>; default <c>http://127.0.0.1:3425/mcp/magpie/hub/omp</c>)
/// to exercise w8's real HTTP MCP client path: initialize, tools/list, tools/call.
/// </summary>
public sealed class MagpieHubLiveTests
{
    private const string DefaultUrl = "http://127.0.0.1:3425/mcp/magpie/hub/omp";

    [Fact]
    public async Task MagpieHub_InitializeListAndCallTool()
    {
        if (Environment.GetEnvironmentVariable("WAIT_LIVE_MAGPIE_HUB") != "1")
        {
            return;
        }

        var url = Environment.GetEnvironmentVariable("WAIT_LIVE_MAGPIE_HUB_URL") ?? DefaultUrl;
        using var http = new HttpClient();
        var trace = new TraceLogger(null);
        await using var connection = new McpConnection(
            new HttpMcpClient(url, new Dictionary<string, string>(), http, trace),
            timeoutMs: 15000,
            trace);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await connection.InitializeAsync(cts.Token);
        var tools = await connection.ListToolsAsync(cts.Token);
        Assert.NotEmpty(tools);

        // browse__status is side-effect free; otherwise prefer any tool without required arguments.
        var tool = tools.FirstOrDefault(t => t.Name == "browse__status")
            ?? tools.First(t =>
            {
                using var schema = JsonDocument.Parse(t.InputSchemaJson);
                return schema.RootElement.TryGetProperty("properties", out var props) &&
                    props.ValueKind == JsonValueKind.Object &&
                    !props.EnumerateObject().Any(p =>
                        schema.RootElement.TryGetProperty("required", out var required) &&
                        required.ValueKind == JsonValueKind.Array &&
                        required.EnumerateArray().Any(r => r.GetString() == p.Name));
            });

        using var argsDoc = JsonDocument.Parse("{}");
        var result = await connection.CallToolAsync(tool.Name, argsDoc.RootElement.Clone(), cts.Token);
        Assert.False(result.IsError, result.Output);
        Assert.False(string.IsNullOrWhiteSpace(result.Output));
    }
}
