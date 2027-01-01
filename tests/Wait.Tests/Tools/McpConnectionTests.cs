using System.Diagnostics;
using System.Text.Json;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Tools;

[Collection("TimingSensitive")]
public sealed class McpConnectionTests
{
    private sealed class DelegateTransport : IMcpTransport
    {
        public List<(string Method, JsonElement? Parameters)> Requests { get; } = new();
        public List<(string Method, JsonElement? Parameters)> Notifications { get; } = new();
        public Func<string, JsonElement?, CancellationToken, Task<JsonElement>> OnRequest { get; set; } =
            (_, _, _) => throw new InvalidOperationException("Not configured");
        public Func<string, JsonElement?, CancellationToken, Task> OnNotify { get; set; } = (_, _, _) => Task.CompletedTask;
        public bool Alive { get; set; } = true;
        public bool IsAlive => Alive;
        public bool Disposed { get; private set; }

        public Task<JsonElement> RequestAsync(string method, JsonElement? parameters, CancellationToken ct)
        {
            lock (Requests)
            {
                Requests.Add((method, parameters?.Clone()));
            }

            return OnRequest(method, parameters, ct);
        }

        public Task NotifyAsync(string method, JsonElement? parameters, CancellationToken ct)
        {
            lock (Notifications)
            {
                Notifications.Add((method, parameters?.Clone()));
            }

            return OnNotify(method, parameters, ct);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public async Task ListTools_UsesCatalogTimeoutOverride()
    {
        var transport = new DelegateTransport
        {
            OnRequest = async (method, _, ct) =>
            {
                if (method == "tools/list")
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }

                return Json("{}");
            },
        };
        var trace = new TraceLogger(null);
        await using var connection = new McpConnection(transport, timeoutMs: 5000, trace);

        var stopwatch = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => connection.ListToolsAsync(CancellationToken.None, maxPages: 20, timeoutMs: 80));
        stopwatch.Stop();

        Assert.Contains("80 ms", ex.Message);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Catalog timeout took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task Initialize_SendsProtocolVersionAndInitializedNotification()
    {
        var transport = new DelegateTransport
        {
            OnRequest = (_, _, _) => Task.FromResult(Json("""{"protocolVersion":"2025-03-26"}""")),
        };
        using var trace = new TraceLogger(null);
        await using var connection = new McpConnection(transport, 2000, trace);

        await connection.InitializeAsync(CancellationToken.None);

        var request = Assert.Single(transport.Requests);
        Assert.Equal("initialize", request.Method);
        Assert.NotNull(request.Parameters);
        Assert.Equal("2025-03-26", request.Parameters!.Value.GetProperty("protocolVersion").GetString());
        Assert.Equal("w8", request.Parameters.Value.GetProperty("clientInfo").GetProperty("name").GetString());
        Assert.Equal(McpConnection.ClientVersion, request.Parameters.Value.GetProperty("clientInfo").GetProperty("version").GetString());
        Assert.NotEqual("19.4.0", McpConnection.ClientVersion);

        var notification = Assert.Single(transport.Notifications);
        Assert.Equal("notifications/initialized", notification.Method);
        Assert.Null(notification.Parameters);
    }

    [Fact]
    public void ClientVersion_IsDerivedFromAssemblyNotHardcodedOmpVersion()
    {
        var version = typeof(McpConnection).Assembly.GetName().Version;
        Assert.NotNull(version);
        var expected = $"{version!.Major}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}";

        Assert.Equal(expected, McpConnection.ClientVersion);
        Assert.NotEqual("19.4.0", McpConnection.ClientVersion);
    }

    [Fact]
    public async Task ListTools_FollowsNextCursorAcrossPages()
    {
        var cursors = new List<string?>();
        var transport = new DelegateTransport
        {
            OnRequest = (method, parameters, _) =>
            {
                Assert.Equal("tools/list", method);
                var cursor = parameters.HasValue && parameters.Value.TryGetProperty("cursor", out var c)
                    ? c.GetString()
                    : null;
                cursors.Add(cursor);
                return cursor switch
                {
                    null => Task.FromResult(Json("""{"tools":[{"name":"t1","description":"One","inputSchema":{"type":"object"}}],"nextCursor":"c1"}""")),
                    "c1" => Task.FromResult(Json("""{"tools":[{"name":"t2","description":"Two"}],"nextCursor":"c2"}""")),
                    "c2" => Task.FromResult(Json("""{"tools":[{"name":"t3","description":"Three"}]}""")),
                    _ => Task.FromResult(Json("""{"tools":[]}""")),
                };
            },
        };
        using var trace = new TraceLogger(null);
        await using var connection = new McpConnection(transport, 2000, trace);

        var tools = await connection.ListToolsAsync(CancellationToken.None);

        Assert.Equal(new List<string> { "t1", "t2", "t3" }, tools.Select(t => t.Name).ToArray());
        Assert.Equal(new List<string?> { null, "c1", "c2" }, cursors.ToArray());
        Assert.Equal("One", tools[0].Description);
        Assert.Equal("""{"type":"object"}""", tools[0].InputSchemaJson);
        Assert.Equal(McpToolDescriptor.DefaultInputSchema, tools[1].InputSchemaJson);
    }

    [Fact]
    public async Task ListTools_StopsOnRepeatedCursor()
    {
        var transport = new DelegateTransport
        {
            OnRequest = (_, _, _) => Task.FromResult(Json("""{"tools":[{"name":"loop"}],"nextCursor":"same"}""")),
        };
        using var trace = new TraceLogger(null);
        await using var connection = new McpConnection(transport, 2000, trace);

        var tools = await connection.ListToolsAsync(CancellationToken.None);

        Assert.Equal(2, transport.Requests.Count);
        Assert.Equal(2, tools.Count);
    }

    [Fact]
    public async Task ListTools_StopsAtMaxPageLimit()
    {
        var page = 0;
        var transport = new DelegateTransport
        {
            OnRequest = (_, _, _) =>
            {
                page++;
                return Task.FromResult(Json($$"""{"tools":[{"name":"t{{page}}"}],"nextCursor":"p{{page}}"}"""));
            },
        };
        using var trace = new TraceLogger(null);
        await using var connection = new McpConnection(transport, 2000, trace);

        var tools = await connection.ListToolsAsync(CancellationToken.None, maxPages: 20);

        Assert.Equal(20, page);
        Assert.Equal(20, tools.Count);
    }

    [Fact]
    public async Task CallTool_MapsContentAndPassesArgumentsThrough()
    {
        var transport = new DelegateTransport();
        var imageBytes = new byte[] { 9, 8, 7 };
        var imageBase64 = Convert.ToBase64String(imageBytes);
        transport.OnRequest = (method, parameters, _) =>
        {
            Assert.Equal("tools/call", method);
            return Task.FromResult(Json(
                "{\"content\":[" +
                "{\"type\":\"text\",\"text\":\"first\"}," +
                "{\"type\":\"image\",\"data\":\"" + imageBase64 + "\",\"mimeType\":\"image/webp\"}," +
                "{\"type\":\"resource\",\"resource\":{\"uri\":\"file:///a.txt\",\"text\":\"res\"}}," +
                "{\"type\":\"text\",\"text\":\"last\"}]," +
                "\"isError\":true}"));
        };
        using var trace = new TraceLogger(null);
        await using var connection = new McpConnection(transport, 2000, trace);

        var result = await connection.CallToolAsync("my_tool", Json("{\"k\":\"v\"}"), CancellationToken.None);

        Assert.Equal("first\nres\nlast", result.Output);
        Assert.True(result.IsError);
        var image = Assert.Single(result.Images!);
        Assert.Equal("image/webp", image.MimeType);
        Assert.Equal(imageBytes, image.Data);

        var parameters = Assert.Single(transport.Requests).Parameters!.Value;
        Assert.Equal("my_tool", parameters.GetProperty("name").GetString());
        Assert.Equal("v", parameters.GetProperty("arguments").GetProperty("k").GetString());
    }

    [Fact]
    public async Task CallTool_ResourceUriIsIncludedWhenNoText()
    {
        var transport = new DelegateTransport
        {
            OnRequest = (_, _, _) => Task.FromResult(Json(
                """{"content":[{"type":"resource","resource":{"uri":"file:///a.txt"}}]}""")),
        };
        using var trace = new TraceLogger(null);
        await using var connection = new McpConnection(transport, 2000, trace);

        var result = await connection.CallToolAsync("t", Json("{}"), CancellationToken.None);

        Assert.Equal("file:///a.txt", result.Output);
        Assert.False(result.IsError);
    }

    [Fact]
    public async Task CallTool_ProtocolErrorPropagates()
    {
        var transport = new DelegateTransport
        {
            OnRequest = (_, _, _) => Task.FromException<JsonElement>(
                new McpProtocolException(-32602, "Invalid params", Json("""{"field":"name"}"""))),
        };
        using var trace = new TraceLogger(null);
        await using var connection = new McpConnection(transport, 2000, trace);

        var ex = await Assert.ThrowsAsync<McpProtocolException>(() =>
            connection.CallToolAsync("t", Json("{}"), CancellationToken.None));

        Assert.Equal(-32602, ex.Code);
        Assert.Equal("Invalid params", ex.Message);
        Assert.Equal("name", ex.ErrorData!.Value.GetProperty("field").GetString());
    }

    [Fact]
    public async Task CallTool_TimeoutThrowsTimeoutException_ButCallerCancellationPropagates()
    {
        var transport = new DelegateTransport
        {
            OnRequest = async (_, _, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("{}");
            },
        };
        using var trace = new TraceLogger(null);
        await using var connection = new McpConnection(transport, 60, trace);

        var started = Environment.TickCount64;
        await Assert.ThrowsAsync<TimeoutException>(() =>
            connection.CallToolAsync("t", Json("{}"), CancellationToken.None));
        var elapsed = Environment.TickCount64 - started;
        Assert.True(elapsed < 2000, $"Timeout took too long: {elapsed} ms");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            connection.CallToolAsync("t", Json("{}"), cts.Token));
    }
}
