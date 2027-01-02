using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Protocol;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class McpResolveTests
{
    [Fact]
    public void MergePriorityDedupDisabledAndNormalization()
    {
        var envVar = "W8_MCP_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(envVar, "secret-token");
        try
        {
            var config = new WaitConfig
            {
                Mcp = new McpConfig
                {
                    Timeout = new McpTimeoutConfig { Startup = 1234, Execution = 1234 },
                    Servers = new Dictionary<string, McpServerConfig>
                    {
                        ["shared"] = new()
                        {
                            Type = "local",
                            Command = new List<string> { "cfg-exe", "--flag" },
                            Timeout = new McpTimeoutConfig { Startup = 999, Execution = 999 },
                        },
                        ["disabled-cfg"] = new()
                        {
                            Type = "remote",
                            Url = "http://cfg-disabled/mcp",
                            Disabled = true,
                        },
                        ["cfg-only"] = new()
                        {
                            Type = "remote",
                            Url = "http://cfg-only/mcp",
                            Headers = new Dictionary<string, string>
                            {
                                ["Authorization"] = "Bearer {env:" + envVar + "}",
                            },
                        },
                    },
                },
            };

            var session = new List<SessionMcpServerConfig>
            {
                new("shared", Type: "http", Url: "http://session/shared"),
                new("disabled-cfg", Type: "http", Url: "http://session/disabled"),
                new("session-only", Type: "http", Url: "http://session/only", Headers: new Dictionary<string, string> { ["X-S"] = "1" }),
                new("session-stdio", Type: "local", Command: "sess-exe", Args: new List<string> { "a", "b" }, Env: new Dictionary<string, string> { ["K"] = "V" }),
            };

            var compat = new OmpCompatSnapshot(null, null, [], [], new Dictionary<string, OmpMcpEntry>
            {
                ["shared"] = new(Type: "http", Url: "http://compat/shared"),
                ["session-only"] = new(Type: "http", Url: "http://compat/session-only"),
                ["omp-http"] = new(Type: "http", Url: "http://compat/http"),
                ["omp-local"] = new(Type: "stdio", Command: "omp-exe", Args: new List<string> { "-y", "pkg" }, Env: new Dictionary<string, string> { ["O"] = "1" }),
                ["omp-disabled"] = new(Type: "http", Url: "http://compat/disabled", Disabled: true),
                ["omp-remote"] = new(Type: "remote", Url: "http://compat/remote"),
            });

            var specs = McpManager.ResolveServers(config, compat, session);

            Assert.Equal(
                new List<string> { "shared", "cfg-only", "session-only", "session-stdio", "omp-http", "omp-local", "omp-remote" },
                specs.Select(s => s.Name).ToArray());

            var shared = specs[0];
            Assert.False(shared.IsRemote);
            Assert.Equal(new List<string> { "cfg-exe", "--flag" }, shared.Args);
            Assert.Equal(999, shared.TimeoutMs);

            var cfgOnly = specs[1];
            Assert.True(cfgOnly.IsRemote);
            Assert.Equal("http://cfg-only/mcp", cfgOnly.Url);
            Assert.Equal("Bearer secret-token", cfgOnly.Headers["Authorization"]);
            Assert.Equal(1234, cfgOnly.TimeoutMs);

            var sessionOnly = specs[2];
            Assert.True(sessionOnly.IsRemote);
            Assert.Equal("http://session/only", sessionOnly.Url);
            Assert.Equal("1", sessionOnly.Headers["X-S"]);
            Assert.Equal(1234, sessionOnly.TimeoutMs);

            var sessionStdio = specs[3];
            Assert.False(sessionStdio.IsRemote);
            Assert.Equal(new List<string> { "sess-exe", "a", "b" }, sessionStdio.Args);
            Assert.Equal("V", sessionStdio.Environment["K"]);

            var ompHttp = specs[4];
            Assert.True(ompHttp.IsRemote);
            Assert.Equal(1234, ompHttp.TimeoutMs);

            var ompLocal = specs[5];
            Assert.False(ompLocal.IsRemote);
            Assert.Equal(new List<string> { "omp-exe", "-y", "pkg" }, ompLocal.Args);
            Assert.Equal("1", ompLocal.Environment["O"]);

            Assert.True(specs[6].IsRemote);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, null);
        }
    }

    [Fact]
    public void Resolution_DefaultTimeoutAndEmptySources()
    {
        var config = new WaitConfig
        {
            Mcp = new McpConfig
            {
                Servers = new Dictionary<string, McpServerConfig>
                {
                    ["a"] = new() { Type = "remote", Url = "http://localhost/mcp" },
                },
            },
        };

        var specs = McpManager.ResolveServers(config, McpTestData.EmptyCompat(), []);

        Assert.Single(specs);
        Assert.Equal(30000, specs[0].TimeoutMs);
        Assert.Equal(30000, McpManager.ResolveServers(new WaitConfig(), null, null).Count == 0 ? 30000 : 0);
    }
}

[Collection("TimingSensitive")]
public sealed class McpStdioTests
{
    private sealed class StdioTestContext : IAsyncDisposable
    {
        public McpManager Manager { get; private set; } = null!;
        public ToolRegistry Registry { get; } = new();
        public TraceLogger Trace { get; } = new(null);
        public FakeProcessRunner Runner { get; private set; } = null!;

        public static async Task<StdioTestContext> CreateAsync(
            Func<FakeChildProcess, int, Task> script,
            WaitConfig config,
            McpManagerOptions? options = null,
            IReadOnlyList<SessionMcpServerConfig>? session = null)
        {
            var context = new StdioTestContext();
            context.Runner = new FakeProcessRunner(script);
            context.Manager = await McpManager.CreateAsync(
                config,
                McpTestData.EmptyCompat(),
                session ?? [],
                context.Registry,
                context.Runner,
                context.Trace,
                options);
            return context;
        }

        public async ValueTask DisposeAsync()
        {
            if (Manager is not null)
            {
                await Manager.DisposeAsync();
            }

            Trace.Dispose();
        }
    }

    private static WaitConfig Config(string name = "alpha", int timeoutMs = 3000, int? startupTimeoutMs = null)
    {
        return new WaitConfig
        {
            Mcp = new McpConfig
            {
                Servers = new Dictionary<string, McpServerConfig>
                {
                    [name] = new()
                    {
                        Type = "local",
                        Command = new List<string> { "fake-mcp", "--root" },
                        TimeoutMs = startupTimeoutMs is null ? timeoutMs : null,
                        Timeout = startupTimeoutMs is null
                            ? null
                            : new McpTimeoutConfig { Startup = startupTimeoutMs, Execution = timeoutMs },
                    },
                },
            },
        };
    }

    private static Func<FakeChildProcess, int, Task> Script(
        Func<FakeChildProcess, int, string, JsonElement?, JsonElement?, string?> handler) =>
        (process, index) => TestStdioServer.RunAsync(process, (_, method, parameters, id) => handler(process, index, method, parameters, id));

    private static string InitResult() =>
        "{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{\"tools\":{}},\"serverInfo\":{\"name\":\"fake\",\"version\":\"1\"}}";

    private static string ToolsListResult(string prefix, int count, int schemaPadding = 0)
    {
        var padding = schemaPadding > 0 ? new string('x', schemaPadding) : string.Empty;
        var tools = Enumerable.Range(0, count).Select(i =>
            $"{{\"name\":\"{prefix}{i}\",\"description\":\"Tool {i}\",\"inputSchema\":{{\"type\":\"object\",\"description\":\"{padding}\",\"properties\":{{}}}}}}");
        return "{\"tools\":[" + string.Join(',', tools) + "]}";
    }

    private static Func<FakeChildProcess, int, Task> ListToolsScript(string prefix, int count, int schemaPadding = 0) =>
        Script((_, _, method, parameters, id) =>
        {
            switch (method)
            {
                case "initialize":
                    return TestStdioServer.Result(id, InitResult());
                case "notifications/initialized":
                    return null;
                case "tools/list":
                    return TestStdioServer.Result(id, ToolsListResult(prefix, count, schemaPadding));
                default:
                    return null;
            }
        });

    [Fact]
    public async Task Stdio_OversizedServer_IsDeferredAndOmittedFromTopLevelTools()
    {
        await using var context = await StdioTestContext.CreateAsync(ListToolsScript("t", 13), Config());

        Assert.Equal(13, await context.Manager.ConnectedToolCountAsync());
        Assert.Equal(13, context.Manager.DeferredToolCount);
        Assert.Empty(context.Registry.All);
        Assert.Empty(context.Registry.ToSpecs());
        Assert.Equal(13, context.Registry.AllTools.Count);
        Assert.True(context.Registry.TryGet("alpha/t0", out _));
        Assert.False(context.Registry.TryGetVisible("alpha/t0", out _));
    }

    [Fact]
    public async Task Stdio_TwelveTools_StayDirectByDefault()
    {
        await using var context = await StdioTestContext.CreateAsync(ListToolsScript("t", 12), Config());

        Assert.Equal(0, context.Manager.DeferredToolCount);
        Assert.Equal(12, context.Registry.All.Count);
        Assert.True(context.Registry.TryGetVisible("alpha/t11", out _));
    }

    [Fact]
    public async Task Stdio_CodeModeDisabled_NeverDefersOversizedServer()
    {
        var config = Config();
        config.CodeMode = new CodeModeConfig { Enabled = false };
        await using var context = await StdioTestContext.CreateAsync(ListToolsScript("t", 13), config);

        Assert.Equal(0, context.Manager.DeferredToolCount);
        Assert.Equal(13, context.Registry.All.Count);
        Assert.True(context.Registry.TryGetVisible("alpha/t0", out _));
    }

    [Fact]
    public async Task Stdio_SchemaTokenBudget_DefersServerPastBudget()
    {
        var config = Config();
        config.CodeMode = new CodeModeConfig { MaxDirectSchemaTokens = 1000 };
        await using var context = await StdioTestContext.CreateAsync(
            ListToolsScript("t", 1, schemaPadding: 8000),
            config);

        Assert.Equal(1, context.Manager.DeferredToolCount);
        Assert.Empty(context.Registry.All);
        Assert.True(context.Registry.TryGet("alpha/t0", out _));

        var directConfig = Config();
        directConfig.CodeMode = new CodeModeConfig { MaxDirectSchemaTokens = 1000 };
        await using var directContext = await StdioTestContext.CreateAsync(
            ListToolsScript("t", 1),
            directConfig);
        Assert.Equal(0, directContext.Manager.DeferredToolCount);
        Assert.Single(directContext.Registry.All);
    }

    [Fact]
    public async Task Stdio_RegistersToolsWithPaginationSchemaAndPermissions()
    {
        var initializeParams = new List<JsonElement>();
        var listParams = new List<JsonElement?>();
        var script = Script((_, _, method, parameters, id) =>
        {
            switch (method)
            {
                case "initialize":
                    if (parameters.HasValue) initializeParams.Add(parameters.Value.Clone());
                    return TestStdioServer.Result(id, InitResult());
                case "notifications/initialized":
                    return null;
                case "tools/list":
                    listParams.Add(parameters?.Clone());
                    var cursor = parameters.HasValue && parameters.Value.TryGetProperty("cursor", out var c) ? c.GetString() : null;
                    if (cursor == "p1")
                    {
                        return TestStdioServer.Result(id,
                            "{\"tools\":[{\"name\":\"second\",\"description\":\"Second tool\",\"inputSchema\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"string\"}}}}]}");
                    }

                    return TestStdioServer.Result(id,
                        "{\"tools\":[{\"name\":\"first\",\"description\":\"First tool\",\"inputSchema\":{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"number\"}}}}],\"nextCursor\":\"p1\"}");
                default:
                    return null;
            }
        });

        await using var context = await StdioTestContext.CreateAsync(script, Config());

        Assert.Equal(new List<string> { "alpha" }, context.Manager.ServerNames);
        Assert.Empty(context.Manager.Warnings);
        Assert.Equal(2, await context.Manager.ConnectedToolCountAsync());
        Assert.Equal(1, context.Runner.StartCount);

        var start = context.Runner.Starts[0];
        Assert.Equal("fake-mcp", start.FileName);
        Assert.Equal(new List<string> { "--root" }, start.Args);

        Assert.True(context.Registry.TryGet("alpha/first", out var first));
        Assert.Equal("First tool", first.Description);
        Assert.Equal("alpha_first", first.PermissionAction);
        Assert.Equal("*", first.PermissionResource(JsonDocument.Parse("{}").RootElement, "."));
        using (var schema = JsonDocument.Parse(first.ParametersJsonSchema))
        {
            Assert.Equal("number", schema.RootElement.GetProperty("properties").GetProperty("a").GetProperty("type").GetString());
        }

        Assert.True(context.Registry.TryGet("alpha/second", out var second));
        Assert.Equal("Second tool", second.Description);

        Assert.Equal(2, listParams.Count);
        Assert.False(listParams[0].HasValue);
        Assert.Equal("p1", listParams[1]!.Value.GetProperty("cursor").GetString());

        Assert.Single(initializeParams);
        Assert.Equal("2025-03-26", initializeParams[0].GetProperty("protocolVersion").GetString());
        Assert.Equal("w8", initializeParams[0].GetProperty("clientInfo").GetProperty("name").GetString());
        Assert.Equal(McpConnection.ClientVersion, initializeParams[0].GetProperty("clientInfo").GetProperty("version").GetString());
    }

    [Fact]
    public async Task Stdio_ToolsCallMapsTextImagesAndIsError()
    {
        JsonElement? capturedCall = null;
        var pngBytes = new byte[] { 1, 2, 3, 4 };
        var pngBase64 = Convert.ToBase64String(pngBytes);
        var script = Script((_, _, method, parameters, id) =>
        {
            switch (method)
            {
                case "initialize":
                    return TestStdioServer.Result(id, InitResult());
                case "notifications/initialized":
                    return null;
                case "tools/list":
                    return TestStdioServer.Result(id,
                        "{\"tools\":[{\"name\":\"echo\",\"description\":\"Echo tool\"}]}");
                case "tools/call":
                    capturedCall = parameters?.Clone();
                    return TestStdioServer.Result(id,
                        "{\"content\":[{\"type\":\"text\",\"text\":\"hello\"}," +
                        "{\"type\":\"image\",\"data\":\"" + pngBase64 + "\",\"mimeType\":\"image/png\"}," +
                        "{\"type\":\"text\",\"text\":\"world\"}],\"isError\":true}");
                default:
                    return null;
            }
        });

        await using var context = await StdioTestContext.CreateAsync(script, Config());
        Assert.True(context.Registry.TryGet("alpha/echo", out var tool));
        Assert.Equal("""{"type":"object","properties":{}}""", tool.ParametersJsonSchema);

        var invocation = McpTestData.Invocation("{\"message\":\"hi\",\"n\":2}");
        var result = await tool.ExecuteAsync(invocation, CancellationToken.None);

        Assert.Equal("hello\nworld", result.Output);
        Assert.True(result.IsError);
        Assert.NotNull(result.Images);
        var image = Assert.Single(result.Images!);
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal(pngBytes, image.Data);

        Assert.NotNull(capturedCall);
        Assert.Equal("echo", capturedCall!.Value.GetProperty("name").GetString());
        var arguments = capturedCall.Value.GetProperty("arguments");
        Assert.Equal("hi", arguments.GetProperty("message").GetString());
        Assert.Equal(2, arguments.GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task Stdio_ToolsCallTimeoutReturnsErrorResult()
    {
        var script = Script((_, _, method, parameters, id) =>
        {
            switch (method)
            {
                case "initialize":
                    return TestStdioServer.Result(id, InitResult());
                case "notifications/initialized":
                    return null;
                case "tools/list":
                    return TestStdioServer.Result(id, "{\"tools\":[{\"name\":\"slow\",\"description\":\"Slow\"}]}");
                case "tools/call":
                    return null; // never responds
                default:
                    return null;
            }
        });

        // Only the tools/call timeout is under test; give startup a deterministic margin under load.
        await using var context = await StdioTestContext.CreateAsync(script, Config(timeoutMs: 120, startupTimeoutMs: 5000));
        Assert.True(context.Registry.TryGet("alpha/slow", out var tool));

        var result = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("timed out", result.Output);
        // Timeouts are not transport interruptions: no reconnect retry.
        Assert.Equal(1, context.Runner.StartCount);
    }

    [Fact]
    public async Task ProtocolError_DoesNotRetryOrKillStdioProcess()
    {
        var callCount = 0;
        var script = Script((_, _, method, parameters, id) =>
        {
            switch (method)
            {
                case "initialize":
                    return TestStdioServer.Result(id, InitResult());
                case "notifications/initialized":
                    return null;
                case "tools/list":
                    return TestStdioServer.Result(id, "{\"tools\":[{\"name\":\"strict\",\"description\":\"Strict\"}]}");
                case "tools/call":
                    callCount++;
                    return TestStdioServer.Error(id, -32602, "invalid params");
                default:
                    return null;
            }
        });

        await using var context = await StdioTestContext.CreateAsync(script, Config());
        Assert.True(context.Registry.TryGet("alpha/strict", out var tool));

        var first = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);
        Assert.True(first.IsError);
        Assert.Contains("invalid params", first.Output);
        Assert.Equal(1, context.Runner.StartCount);
        Assert.Equal(1, callCount);
        Assert.False(context.Runner.Processes[0].Killed);

        var second = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);
        Assert.True(second.IsError);
        Assert.Equal(1, context.Runner.StartCount);
        Assert.Equal(2, callCount);
        Assert.False(context.Runner.Processes[0].Killed);
    }

    [Fact]
    public async Task IdleReap_DoesNotTearDownActiveCall()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        var script = Script((_, _, method, parameters, id) =>
        {
            switch (method)
            {
                case "initialize":
                    return TestStdioServer.Result(id, InitResult());
                case "notifications/initialized":
                    return null;
                case "tools/list":
                    return TestStdioServer.Result(id, "{\"tools\":[{\"name\":\"slow\",\"description\":\"Slow\"}]}");
                case "tools/call":
                    entered.TrySetResult();
                    release.Wait(TimeSpan.FromSeconds(10));
                    return TestStdioServer.Result(id, "{\"content\":[{\"type\":\"text\",\"text\":\"done\"}]}");
                default:
                    return null;
            }
        });

        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var options = new McpManagerOptions
        {
            Clock = () => now,
            IdleTimeoutMs = 60_000,
            IdleReapIntervalMs = 3_600_000,
        };

        await using var context = await StdioTestContext.CreateAsync(script, Config(), options);
        Assert.True(context.Registry.TryGet("alpha/slow", out var tool));

        var callTask = tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        now = now.AddSeconds(120);
        Assert.Equal(0, await context.Manager.ReapIdleAsync());
        Assert.False(context.Runner.Processes[0].Killed);

        release.Set();
        var result = await callTask;
        Assert.False(result.IsError, result.Output);
        Assert.Equal("done", result.Output);
        Assert.Equal(1, context.Runner.StartCount);
    }

    [Fact]
    public async Task Stdio_IdleReapKillsProcessAndNextCallReconnects()
    {
        var script = Script((_, _, method, parameters, id) =>
        {
            switch (method)
            {
                case "initialize":
                    return TestStdioServer.Result(id, InitResult());
                case "notifications/initialized":
                    return null;
                case "tools/list":
                    return TestStdioServer.Result(id, "{\"tools\":[{\"name\":\"ping\",\"description\":\"Ping\"}]}");
                case "tools/call":
                    return TestStdioServer.Result(id, "{\"content\":[{\"type\":\"text\",\"text\":\"pong\"}]}");
                default:
                    return null;
            }
        });

        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var options = new McpManagerOptions
        {
            Clock = () => now,
            IdleTimeoutMs = 60_000,
            IdleReapIntervalMs = 3_600_000,
        };

        await using var context = await StdioTestContext.CreateAsync(script, Config(), options);
        Assert.True(context.Registry.TryGet("alpha/ping", out var tool));
        Assert.Equal(1, context.Runner.StartCount);

        var first = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);
        Assert.Equal("pong", first.Output);
        var process1 = context.Runner.Processes[0];
        Assert.False(process1.Killed);

        // Advance past the idle threshold and reap explicitly.
        now = now.AddSeconds(120);
        Assert.Equal(1, await context.Manager.ReapIdleAsync());
        Assert.True(process1.Killed);
        Assert.True(process1.Disposed);

        // Next call transparently starts a fresh process.
        var second = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);
        Assert.Equal("pong", second.Output);
        Assert.False(second.IsError);
        Assert.Equal(2, context.Runner.StartCount);
        var process2 = context.Runner.Processes[1];
        Assert.False(process2.Killed);

        // Idle expiry is also detected lazily on the next call (no explicit reap needed).
        now = now.AddSeconds(120);
        var third = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);
        Assert.Equal("pong", third.Output);
        Assert.Equal(3, context.Runner.StartCount);
        Assert.True(process2.Killed);
        Assert.False(context.Runner.Processes[2].Killed);
    }

    [Fact]
    public async Task Stdio_ToolCallFailureAfterSendDoesNotReplayAndReportsUnknown()
    {
        var callsReceived = 0;
        var script = Script((process, index, method, parameters, id) =>
        {
            switch (method)
            {
                case "initialize":
                    return TestStdioServer.Result(id, InitResult());
                case "notifications/initialized":
                    return null;
                case "tools/list":
                    return TestStdioServer.Result(id, "{\"tools\":[{\"name\":\"flaky\",\"description\":\"Flaky\"}]}");
                case "tools/call":
                    Interlocked.Increment(ref callsReceived);
                    if (index == 0)
                    {
                        // The server received the call and exited before answering.
                        process.SimulateExit();
                        return null;
                    }

                    return TestStdioServer.Result(id, "{\"content\":[{\"type\":\"text\",\"text\":\"recovered\"}]}");
                default:
                    return null;
            }
        });

        await using var context = await StdioTestContext.CreateAsync(script, Config());
        Assert.True(context.Registry.TryGet("alpha/flaky", out var tool));

        var first = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);

        Assert.True(first.IsError);
        Assert.Contains("result_unknown", first.Output);
        Assert.Equal(1, Volatile.Read(ref callsReceived));
        Assert.Equal(1, context.Runner.StartCount);

        // The next independent call reconnects and executes; the failed call was not replayed.
        var second = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);
        Assert.False(second.IsError);
        Assert.Equal("recovered", second.Output);
        Assert.Equal(2, Volatile.Read(ref callsReceived));
        Assert.Equal(2, context.Runner.StartCount);
    }

    [Fact]
    public async Task Stdio_ConnectionSetupFailureBeforeToolCallReconnectsWithinRetryBudget()
    {
        var toolCallsReceived = 0;
        var script = Script((process, index, method, parameters, id) =>
        {
            switch (method)
            {
                case "initialize":
                    if (index == 1)
                    {
                        // First reconnect attempt fails during initialization: the tool was never sent.
                        process.SimulateExit();
                        return null;
                    }

                    return TestStdioServer.Result(id, InitResult());
                case "notifications/initialized":
                    return null;
                case "tools/list":
                    return TestStdioServer.Result(id, "{\"tools\":[{\"name\":\"flaky\",\"description\":\"Flaky\"}]}");
                case "tools/call":
                    Interlocked.Increment(ref toolCallsReceived);
                    return TestStdioServer.Result(id, "{\"content\":[{\"type\":\"text\",\"text\":\"recovered\"}]}");
                default:
                    return null;
            }
        });

        await using var context = await StdioTestContext.CreateAsync(script, Config());
        Assert.True(context.Registry.TryGet("alpha/flaky", out var tool));

        // Kill the discovered connection so the next call has to reconnect.
        context.Runner.Processes[0].SimulateExit();

        var result = await tool.ExecuteAsync(McpTestData.Invocation(), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal("recovered", result.Output);
        Assert.Equal(1, Volatile.Read(ref toolCallsReceived));
        Assert.Equal(3, context.Runner.StartCount);
    }

    [Fact]
    public async Task CreateAsync_FailuresBecomeWarningsAndDisposeKillsChildren()
    {
        var failingScript = Script((process, _, method, parameters, id) =>
        {
            // Immediately close the stream: handshake fails.
            process.SimulateExit();
            return null;
        });

        var runner = new FakeProcessRunner(async (process, index) =>
        {
            if (index == 0)
            {
                await failingScript(process, index);
                return;
            }

            await TestStdioServer.RunAsync(process, (_, method, parameters, id) =>
            {
                switch (method)
                {
                    case "initialize":
                        return TestStdioServer.Result(id, InitResult());
                    case "notifications/initialized":
                        return null;
                    case "tools/list":
                        return TestStdioServer.Result(id, "{\"tools\":[{\"name\":\"good\",\"description\":\"Good\"}]}");
                    default:
                        return null;
                }
            });
        });

        var config = new WaitConfig
        {
            Mcp = new McpConfig
            {
                Servers = new Dictionary<string, McpServerConfig>
                {
                    ["broken"] = new() { Type = "local", Command = new List<string> { "bad-mcp" }, TimeoutMs = 1000 },
                    ["no-url"] = new() { Type = "remote", Url = "" },
                    ["working"] = new() { Type = "local", Command = new List<string> { "good-mcp" }, TimeoutMs = 1000 },
                },
            },
        };

        var registry = new ToolRegistry();
        using var trace = new TraceLogger(null);
        var manager = await McpManager.CreateAsync(
            config,
            McpTestData.EmptyCompat(),
            [],
            registry,
            runner,
            trace,
            new McpManagerOptions { IdleTimeoutMs = 60_000, IdleReapIntervalMs = 3_600_000 });

        Assert.Equal(new List<string> { "working" }, manager.ServerNames);
        Assert.Equal(2, manager.Warnings.Count);
        Assert.Contains(manager.Warnings, w => w.Contains("broken", StringComparison.Ordinal));
        Assert.Contains(manager.Warnings, w => w.Contains("no-url", StringComparison.Ordinal));
        Assert.Equal(1, await manager.ConnectedToolCountAsync());
        Assert.True(registry.TryGet("working/good", out _));

        var workingProcess = runner.Processes[1];
        Assert.False(workingProcess.Killed);
        await manager.DisposeAsync();
        Assert.True(workingProcess.Killed);
    }

    [Fact]
    public async Task Stdio_McpToolPermissionActionSanitizesServerAndToolNames()
    {
        var script = Script((_, _, method, parameters, id) =>
        {
            switch (method)
            {
                case "initialize":
                    return TestStdioServer.Result(id, InitResult());
                case "notifications/initialized":
                    return null;
                case "tools/list":
                    return TestStdioServer.Result(id,
                        "{\"tools\":[{\"name\":\"get.issue-v2\",\"description\":\"Issue\"}]}");
                default:
                    return null;
            }
        });

        var config = new WaitConfig
        {
            Mcp = new McpConfig
            {
                Servers = new Dictionary<string, McpServerConfig>
                {
                    ["my-server.v2"] = new()
                    {
                        Type = "local",
                        Command = new List<string> { "fake-mcp" },
                    },
                },
            },
        };

        await using var context = await StdioTestContext.CreateAsync(script, config);
        Assert.True(context.Registry.TryGet("my-server.v2/get.issue-v2", out var tool));
        Assert.Equal("my-server_v2_get_issue-v2", tool.PermissionAction);
        Assert.Equal("*", tool.PermissionResource(JsonDocument.Parse("{}").RootElement, "."));
    }

    [Fact]
    public async Task CreateAsync_ConnectsThreeDelayedServersConcurrently_AndKeepsSpecOrder()
    {
        const int ServerCount = 3;
        var inFlight = 0;
        var maxInFlight = 0;

        async Task RunAsync(FakeChildProcess process, int index)
        {
            var reader = new StreamReader(
                process.ServerInput,
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 4096,
                leaveOpen: true);
            try
            {
                while (true)
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    if (line.Length == 0)
                    {
                        continue;
                    }

                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement.Clone();
                    var method = root.TryGetProperty("method", out var methodElement)
                        ? methodElement.GetString() ?? string.Empty
                        : string.Empty;
                    JsonElement? id = root.TryGetProperty("id", out var idElement) ? idElement : null;
                    string? response = null;
                    switch (method)
                    {
                        case "initialize":
                        {
                            var current = Interlocked.Increment(ref inFlight);
                            while (true)
                            {
                                var observed = Volatile.Read(ref maxInFlight);
                                if (observed >= current || Interlocked.CompareExchange(ref maxInFlight, current, observed) == observed)
                                {
                                    break;
                                }
                            }

                            try
                            {
                                await Task.Delay(300).ConfigureAwait(false);
                            }
                            finally
                            {
                                Interlocked.Decrement(ref inFlight);
                            }

                            response = TestStdioServer.Result(id, InitResult());
                            break;
                        }
                        case "notifications/initialized":
                            break;
                        case "tools/list":
                            response = TestStdioServer.Result(
                                id,
                                "{\"tools\":[{\"name\":\"tool" + index + "\",\"description\":\"Tool " + index + "\"}]}");
                            break;
                    }

                    if (response is not null)
                    {
                        await process.WriteServerLineAsync(response).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                // Connection torn down by the test.
            }
        }

        var servers = new Dictionary<string, McpServerConfig>();
        for (var i = 0; i < ServerCount; i++)
        {
            servers[$"s{i}"] = new()
            {
                Type = "local",
                Command = new List<string> { "delayed-mcp" },
                TimeoutMs = 5000,
            };
        }

        var config = new WaitConfig { Mcp = new McpConfig { Servers = servers } };
        var runner = new FakeProcessRunner(RunAsync);
        var registry = new ToolRegistry();
        using var trace = new TraceLogger(null);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var manager = await McpManager.CreateAsync(
            config,
            McpTestData.EmptyCompat(),
            [],
            registry,
            runner,
            trace,
            new McpManagerOptions { IdleTimeoutMs = 60_000, IdleReapIntervalMs = 3_600_000 });
        stopwatch.Stop();
        await using (manager)
        {
            Assert.Equal(new List<string> { "s0", "s1", "s2" }, manager.ServerNames);
            Assert.Empty(manager.Warnings);
            Assert.Equal(ServerCount, await manager.ConnectedToolCountAsync());
            Assert.True(registry.TryGet("s0/tool0", out _));
            Assert.True(registry.TryGet("s1/tool1", out _));
            Assert.True(registry.TryGet("s2/tool2", out _));
            Assert.Equal(ServerCount, Volatile.Read(ref maxInFlight));
            Assert.True(stopwatch.ElapsedMilliseconds < 700, $"CreateAsync took {stopwatch.ElapsedMilliseconds} ms");
        }
    }
}
