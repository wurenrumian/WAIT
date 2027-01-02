using System.Net;
using System.Text.Json;
using Wait.Cli.Tools.Mcp;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class McpLazySessionTests
{
    private const string InitResult =
        """{"protocolVersion":"2025-03-26","capabilities":{"tools":{}},"serverInfo":{"name":"lazy-fake","version":"1"}}""";

    private static string LazyConfig() =>
        RealAcpHarness.DefaultConfig.Replace(
            "\"mcp\": { \"servers\": {} }",
            "\"mcp\": { \"servers\": { \"remote\": { \"type\": \"http\", \"url\": \"http://localhost:7777/mcp\" } } }",
            StringComparison.Ordinal);

    private static string PromptJson(int id, string sessionId, string text) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "session/prompt",
            @params = new
            {
                sessionId,
                prompt = new[] { new { type = "text", text } },
            },
        });

    private static List<string> ToolNames(string requestBody)
    {
        using var doc = JsonDocument.Parse(requestBody);
        if (!doc.RootElement.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return tools.EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString() ?? string.Empty)
            .ToList();
    }

    [Fact]
    public async Task SessionNewAndDelete_DoNotConnectMcp_FirstPromptLazyConnects()
    {
        var handler = new FakeHttpHandler(request =>
        {
            using var doc = JsonDocument.Parse(request.Body!);
            var root = doc.RootElement;
            var method = root.GetProperty("method").GetString() ?? string.Empty;
            JsonElement? id = root.TryGetProperty("id", out var idElement) ? idElement : null;
            return method switch
            {
                "initialize" => McpTestData.JsonResponse(
                    TestStdioServer.Result(id, InitResult),
                    sessionId: "lazy-session"),
                "notifications/initialized" => McpTestData.EmptyResponse(HttpStatusCode.Accepted),
                "tools/list" => McpTestData.JsonResponse(
                    TestStdioServer.Result(
                        id,
                        """{"tools":[{"name":"hello","description":"Say hello","inputSchema":{"type":"object"}}]}""")),
                _ => throw new InvalidOperationException($"Unexpected method {method}"),
            };
        });
        var options = new McpManagerOptions
        {
            IdleTimeoutMs = 60_000,
            IdleReapIntervalMs = 3_600_000,
            HttpMessageHandler = handler,
        };

        await using var h = await RealAcpHarness.StartAsync(LazyConfig(), mcpOptions: options);
        var sid = await h.InitializeAndNewSessionAsync();
        Assert.Empty(handler.Requests);

        // A probe session that is created and deleted without a model turn must not spawn MCP either.
        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":3,"method":"session/new","params":{"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        string probeId;
        using (var probe = await h.ReadUntilIdAsync(3))
        {
            probeId = probe.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;
        }

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 4,
            method = "session/delete",
            @params = new { sessionId = probeId },
        }));
        using (var deleted = await h.ReadUntilIdAsync(4))
        {
            Assert.False(deleted.RootElement.TryGetProperty("error", out _));
        }

        Assert.Empty(handler.Requests);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("hello"));
        await h.SendAsync(PromptJson(5, sid, "hi"));
        var result = await h.ReadPromptResultAsync(5);
        Assert.Equal("end_turn", result.StopReason);
        Assert.NotEmpty(handler.Requests);
        Assert.Contains(handler.Requests, r => r.Body?.Contains("\"tools/list\"", StringComparison.Ordinal) == true);
        Assert.Contains("remote/hello", ToolNames(h.ModelServer.Requests[0].Body));
    }

    [Fact]
    public void McpStructuredResult_PreservesRawOutputAndProvidesBoundedTextFallback()
    {
        using var doc = JsonDocument.Parse(
            """{"content":[],"structuredContent":{"value":{"nested":[1,2,3]}}}""");
        var result = McpConnection.MapToolResult(doc.RootElement);

        Assert.Equal("""{"value":{"nested":[1,2,3]}}""", result.Output);
        Assert.Equal(JsonValueKind.Object, result.RawOutput!.Value.ValueKind);
        Assert.Equal("""{"value":{"nested":[1,2,3]}}""", result.RawOutput.Value.GetRawText());

        var large = new string('x', 20_000);
        var largeJson = JsonSerializer.Serialize(new { structuredContent = new { value = large } });
        using var largeDoc = JsonDocument.Parse(largeJson);
        var largeResult = McpConnection.MapToolResult(largeDoc.RootElement);
        Assert.Contains("structured content truncated", largeResult.Output, StringComparison.Ordinal);
        Assert.True(largeResult.Output.Length < large.Length);
        Assert.Equal(JsonValueKind.Object, largeResult.RawOutput!.Value.ValueKind);

        using var withText = JsonDocument.Parse(
            """{"content":[{"type":"text","text":"plain"}],"structuredContent":{"value":42}}""");
        var withTextResult = McpConnection.MapToolResult(withText.RootElement);
        Assert.Equal("plain", withTextResult.Output);
        Assert.Equal(42, withTextResult.RawOutput!.Value.GetProperty("value").GetInt32());
    }
}
