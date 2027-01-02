using System.Net;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class McpHttpTests
{
    private static (string Method, JsonElement? Id, JsonElement? Params) ParseBody(CapturedHttpRequest request)
    {
        Assert.NotNull(request.Body);
        using var doc = JsonDocument.Parse(request.Body!);
        var root = doc.RootElement;
        var method = root.GetProperty("method").GetString() ?? string.Empty;
        JsonElement? id = root.TryGetProperty("id", out var idElement) ? idElement.Clone() : null;
        JsonElement? parameters = root.TryGetProperty("params", out var paramsElement) ? paramsElement.Clone() : null;
        return (method, id, parameters);
    }

    private static string InitResult() =>
        "{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{\"tools\":{}},\"serverInfo\":{\"name\":\"http-fake\",\"version\":\"1\"}}";

    private static WaitConfig RemoteConfig(string name = "remote", int timeoutMs = 3000, Dictionary<string, string>? headers = null)
    {
        return new WaitConfig
        {
            Mcp = new McpConfig
            {
                Servers = new Dictionary<string, McpServerConfig>
                {
                    [name] = new()
                    {
                        Type = "http",
                        Url = "http://localhost:7777/mcp",
                        Headers = headers,
                        TimeoutMs = timeoutMs,
                    },
                },
            },
        };
    }

    private static McpManagerOptions Options(FakeHttpHandler handler) => new()
    {
        IdleTimeoutMs = 60_000,
        IdleReapIntervalMs = 3_600_000,
        HttpMessageHandler = handler,
    };

    [Fact]
    public async Task Http_InitializeSessionHeaderCustomHeadersAnd202Notification()
    {
        var handler = new FakeHttpHandler(request =>
        {
            var (method, id, _) = ParseBody(request);
            return method switch
            {
                "initialize" => McpTestData.JsonResponse(
                    TestStdioServer.Result(id, InitResult()),
                    sessionId: "sess-123"),
                "notifications/initialized" => McpTestData.EmptyResponse(HttpStatusCode.Accepted),
                "tools/list" => McpTestData.JsonResponse(
                    TestStdioServer.Result(id, "{\"tools\":[{\"name\":\"hello\",\"description\":\"Say hello\",\"inputSchema\":{\"type\":\"object\",\"properties\":{\"who\":{\"type\":\"string\"}}}}]}")),
                "tools/call" => McpTestData.JsonResponse(
                    TestStdioServer.Result(id, "{\"content\":[{\"type\":\"text\",\"text\":\"hi there\"}]}")),
                _ => throw new InvalidOperationException($"Unexpected method {method}"),
            };
        });

        var registry = new ToolRegistry();
        using var trace = new TraceLogger(null);
        await using var manager = await McpManager.CreateAsync(
            RemoteConfig(headers: new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer secret",
                ["X-Custom"] = "abc",
            }),
            McpTestData.EmptyCompat(),
            [],
            registry,
            new FakeProcessRunner((_, _) => Task.CompletedTask),
            trace,
            Options(handler));

        Assert.Equal(new List<string> { "remote" }, manager.ServerNames);
        Assert.Empty(manager.Warnings);
        Assert.Equal(1, await manager.ConnectedToolCountAsync());

        Assert.True(registry.TryGet("remote/hello", out var tool));
        Assert.Equal("Say hello", tool.Description);
        Assert.Equal("remote_hello", tool.PermissionAction);
        Assert.Equal("*", tool.PermissionResource(JsonDocument.Parse("{}").RootElement, "."));

        var callResult = await tool.ExecuteAsync(McpTestData.Invocation("{\"who\":\"orca\"}"), CancellationToken.None);
        Assert.Equal("hi there", callResult.Output);
        Assert.False(callResult.IsError);

        var requests = handler.Requests;
        Assert.Equal(4, requests.Count);
        Assert.All(requests, r =>
        {
            Assert.Equal("POST", r.Method);
            Assert.Equal("http://localhost:7777/mcp", r.Url);
            Assert.Contains("application/json", r.Headers["Accept"]);
            Assert.Contains("text/event-stream", r.Headers["Accept"]);
            Assert.Contains("application/json", r.Headers["Content-Type"]);
            Assert.Equal("Bearer secret", r.Headers["Authorization"]);
            Assert.Equal("abc", r.Headers["X-Custom"]);
        });

        Assert.False(requests[0].Headers.ContainsKey("Mcp-Session-Id"));
        var init = ParseBody(requests[0]);
        Assert.Equal("initialize", init.Method);
        Assert.Equal("2025-03-26", init.Params!.Value.GetProperty("protocolVersion").GetString());

        // Notification: no id, carries the session id returned by initialize, 202 accepted.
        var notification = ParseBody(requests[1]);
        Assert.Equal("notifications/initialized", notification.Method);
        Assert.Null(notification.Id);
        Assert.Equal("sess-123", requests[1].Headers["Mcp-Session-Id"]);

        var list = ParseBody(requests[2]);
        Assert.Equal("tools/list", list.Method);
        Assert.Equal("sess-123", requests[2].Headers["Mcp-Session-Id"]);

        var call = ParseBody(requests[3]);
        Assert.Equal("tools/call", call.Method);
        Assert.Equal("sess-123", requests[3].Headers["Mcp-Session-Id"]);
        Assert.Equal("hello", call.Params!.Value.GetProperty("name").GetString());
        Assert.Equal("orca", call.Params.Value.GetProperty("arguments").GetProperty("who").GetString());
    }

    [Fact]
    public async Task Http_ParsesSseResponsesAndSkipsUnrelatedEvents()
    {
        var handler = new FakeHttpHandler(request =>
        {
            var (method, id, _) = ParseBody(request);
            switch (method)
            {
                case "initialize":
                    return McpTestData.JsonResponse(TestStdioServer.Result(id, InitResult()), sessionId: "sse-session");
                case "notifications/initialized":
                    return McpTestData.EmptyResponse(HttpStatusCode.Accepted);
                case "tools/list":
                    var listSse =
                        ": keep-alive\n" +
                        "event: message\n" +
                        $"data: {{\"jsonrpc\":\"2.0\",\"id\":999,\"method\":\"notifications/progress\",\"params\":{{}}}}\n" +
                        "\n" +
                        "event: message\n" +
                        $"data: {{\"jsonrpc\":\"2.0\",\n" +
                        $"data: \"id\":{id!.Value.GetRawText()},\n" +
                        "data: \"result\":{\"tools\":[{\"name\":\"sse-tool\",\"description\":\"From SSE\"}]}}\n" +
                        "\n";
                    return McpTestData.SseResponse(listSse);
                case "tools/call":
                    var callSse =
                        "event: message\n" +
                        $"data: {{\"jsonrpc\":\"2.0\",\"id\":{id!.Value.GetRawText()},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":\"via sse\"}}]}}}}\n" +
                        "\n";
                    return McpTestData.SseResponse(callSse);
                default:
                    throw new InvalidOperationException($"Unexpected method {method}");
            }
        });

        var registry = new ToolRegistry();
        using var trace = new TraceLogger(null);
        await using var manager = await McpManager.CreateAsync(
            RemoteConfig(),
            McpTestData.EmptyCompat(),
            [],
            registry,
            new FakeProcessRunner((_, _) => Task.CompletedTask),
            trace,
            Options(handler));

        Assert.Equal(new List<string> { "remote" }, manager.ServerNames);
        Assert.True(registry.TryGet("remote/sse-tool", out var tool));
        Assert.Equal("From SSE", tool.Description);

        var result = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);
        Assert.Equal("via sse", result.Output);
        Assert.False(result.IsError);

        // Session id from initialize was sent on the SSE requests too.
        Assert.Equal("sse-session", handler.Requests[2].Headers["Mcp-Session-Id"]);
        Assert.Equal("sse-session", handler.Requests[3].Headers["Mcp-Session-Id"]);
    }

    [Fact]
    public async Task Http_Non2xxInitializeIsWarningAndNotException()
    {
        var handler = new FakeHttpHandler(_ =>
            McpTestData.JsonResponse("boom", status: HttpStatusCode.InternalServerError));

        var registry = new ToolRegistry();
        using var trace = new TraceLogger(null);
        await using var manager = await McpManager.CreateAsync(
            RemoteConfig("failing"),
            McpTestData.EmptyCompat(),
            [],
            registry,
            new FakeProcessRunner((_, _) => Task.CompletedTask),
            trace,
            Options(handler));

        Assert.Empty(manager.ServerNames);
        Assert.Empty(registry.All);
        var warning = Assert.Single(manager.Warnings);
        Assert.Contains("failing", warning);
        Assert.Contains("500", warning);
        Assert.Equal(0, await manager.ConnectedToolCountAsync());
    }

    private sealed class OversizedContent : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            var chunk = new byte[64 * 1024];
            Array.Fill(chunk, (byte)'a');
            for (var i = 0; i < 300; i++)
            {
                await stream.WriteAsync(chunk).ConfigureAwait(false);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task HttpMcp_OversizedResponse_Rejected()
    {
        var handler = new FakeHttpHandler(request =>
        {
            if (request.Method == "DELETE")
            {
                Assert.Equal("big-session", request.Headers["Mcp-Session-Id"]);
                return McpTestData.EmptyResponse(HttpStatusCode.Accepted);
            }

            var (method, id, _) = ParseBody(request);
            return method switch
            {
                "initialize" => McpTestData.JsonResponse(TestStdioServer.Result(id, InitResult()), sessionId: "big-session"),
                "notifications/initialized" => McpTestData.EmptyResponse(HttpStatusCode.Accepted),
                "tools/list" => McpTestData.JsonResponse(
                    TestStdioServer.Result(id, "{\"tools\":[{\"name\":\"huge\"}]}")),
                "tools/call" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new OversizedContent
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") },
                    },
                },
                _ => throw new InvalidOperationException($"Unexpected method {method}"),
            };
        });

        var registry = new ToolRegistry();
        using var trace = new TraceLogger(null);
        await using var manager = await McpManager.CreateAsync(
            RemoteConfig(timeoutMs: 5000),
            McpTestData.EmptyCompat(),
            [],
            registry,
            new FakeProcessRunner((_, _) => Task.CompletedTask),
            trace,
            Options(handler));

        Assert.True(registry.TryGet("remote/huge", out var tool));
        var result = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("exceeded", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Http_EmptySuccessBodyAfterCallDoesNotReplayAndReportsUnknown()
    {
        var callCount = 0;
        var handler = new FakeHttpHandler(request =>
        {
            var (method, id, _) = ParseBody(request);
            return method switch
            {
                "initialize" => McpTestData.JsonResponse(TestStdioServer.Result(id, InitResult())),
                "notifications/initialized" => McpTestData.EmptyResponse(HttpStatusCode.Accepted),
                "tools/list" => McpTestData.JsonResponse(
                    TestStdioServer.Result(id, "{\"tools\":[{\"name\":\"create\"}]}")),
                "tools/call" => Interlocked.Increment(ref callCount) == 1
                    ? McpTestData.EmptyResponse(HttpStatusCode.OK)
                    : McpTestData.JsonResponse(TestStdioServer.Result(id, "{\"content\":[{\"type\":\"text\",\"text\":\"recovered\"}]}")),
                _ => throw new InvalidOperationException($"Unexpected method {method}"),
            };
        });

        var registry = new ToolRegistry();
        using var trace = new TraceLogger(null);
        await using var manager = await McpManager.CreateAsync(
            RemoteConfig(),
            McpTestData.EmptyCompat(),
            [],
            registry,
            new FakeProcessRunner((_, _) => Task.CompletedTask),
            trace,
            Options(handler));

        Assert.True(registry.TryGet("remote/create", out var tool));
        var first = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);
        Assert.True(first.IsError);
        Assert.Contains("result_unknown", first.Output);
        Assert.Equal(1, Volatile.Read(ref callCount));

        var second = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);
        Assert.False(second.IsError);
        Assert.Equal("recovered", second.Output);
        Assert.Equal(2, Volatile.Read(ref callCount));

        // The independent call reconnected (initialize + notifications/initialized).
        Assert.Equal(2, handler.Requests.Count(r => ParseBody(r).Method == "initialize"));
    }

    [Fact]
    public async Task Http_ToolsCallTimeoutReturnsErrorResult()
    {
        var handler = new FakeHttpHandler(request =>
        {
            var (method, id, _) = ParseBody(request);
            return method switch
            {
                "initialize" => McpTestData.JsonResponse(TestStdioServer.Result(id, InitResult())),
                "notifications/initialized" => McpTestData.EmptyResponse(HttpStatusCode.Accepted),
                "tools/list" => McpTestData.JsonResponse(
                    TestStdioServer.Result(id, "{\"tools\":[{\"name\":\"hang\"}]}")),
                "tools/call" => throw new TaskCanceledException("simulated timeout"),
                _ => throw new InvalidOperationException(),
            };
        });

        var registry = new ToolRegistry();
        using var trace = new TraceLogger(null);
        await using var manager = await McpManager.CreateAsync(
            RemoteConfig(timeoutMs: 2000),
            McpTestData.EmptyCompat(),
            [],
            registry,
            new FakeProcessRunner((_, _) => Task.CompletedTask),
            trace,
            Options(handler));

        Assert.True(registry.TryGet("remote/hang", out var tool));
        var result = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("failed", result.Output, StringComparison.OrdinalIgnoreCase);
    }
}
