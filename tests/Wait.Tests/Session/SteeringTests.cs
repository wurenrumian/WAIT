using System.Net;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Platform.Windows;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;
using Wait.Cli.Transport;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SteeringTests
{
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

    private static string SteeringJson(int id, string sessionId, object prompt) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "_session/steering",
            @params = new { sessionId, prompt },
        });

    private static string PermissionResponse(string rawId, string optionId)
    {
        using var doc = JsonDocument.Parse(rawId);
        return JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = doc.RootElement.Clone(),
            result = new { outcome = new { outcome = "selected", optionId } },
        });
    }

    private static string CancelJson(string sessionId) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "session/cancel",
            @params = new { sessionId },
        });

    private static string SessionFile(RealAcpHarness h, string sessionId) =>
        Directory.GetFiles(h.SessionRoot, sessionId + ".jsonl", SearchOption.AllDirectories).Single();

    private static int LineCount(string path) => File.Exists(path) ? File.ReadAllLines(path).Length : 0;

    [Fact]
    public async Task SessionNewAndLoad_AdvertiseSteeringSupport()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        // session/new response (re-read via session/load, which carries the same _meta contract).
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 20,
            method = "session/load",
            @params = new { sessionId = sid, cwd = h.WorkDirectory, mcpServers = Array.Empty<object>() },
        }));
        using var loadResp = await h.ReadUntilIdAsync(20);
        var loadMeta = loadResp.RootElement.GetProperty("result").GetProperty("_meta");
        Assert.True(loadMeta.GetProperty("steering").GetProperty("supported").GetBoolean());

        // Fresh session/new response.
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 21,
            method = "session/new",
            @params = new { cwd = h.WorkDirectory, mcpServers = Array.Empty<object>() },
        }));
        using var newResp = await h.ReadUntilIdAsync(21);
        var meta = newResp.RootElement.GetProperty("result").GetProperty("_meta");
        Assert.True(meta.GetProperty("steering").GetProperty("supported").GetBoolean());
    }

    [Fact]
    public async Task Steering_DuringActiveToolTurn_IsInjectedBeforeNextModelRequest()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_steer", "shell", JsonSerializer.Serialize(new { command = "echo steered" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Steered final."));

        await h.SendAsync(PromptJson(3, sid, "start"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        var permId = perm.RootElement.GetProperty("id").GetRawText();

        await h.SendAsync(SteeringJson(100, sid, new object[]
        {
            new { type = "text", text = "STEER-MID-TURN" },
            new { type = "text", text = "second line" },
        }));
        using var steerResp = await h.ReadUntilIdAsync(100);
        Assert.Equal("injected", steerResp.RootElement.GetProperty("result").GetProperty("outcome").GetString());

        await h.SendAsync(PermissionResponse(permId, "allow_once"));
        var res = await h.ReadPromptResultAsync(3);
        Assert.Equal("end_turn", res.StopReason);
        Assert.Equal("Steered final.", res.Text);
        Assert.True(h.ModelServer.Requests.Count >= 2, "model should be called again after tool result + steer");

        using var doc = JsonDocument.Parse(h.ModelServer.Requests[1].Body);
        var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        var assistantIdx = messages.FindIndex(m =>
            m.GetProperty("role").GetString() == "assistant" &&
            m.TryGetProperty("tool_calls", out var calls) &&
            calls.GetArrayLength() > 0 &&
            calls[0].GetProperty("id").GetString() == "call_steer");
        Assert.True(assistantIdx >= 0, "second request should carry the assistant tool_use");

        // tool_result must directly follow the assistant tool_use, then the steer user message.
        Assert.Equal("tool", messages[assistantIdx + 1].GetProperty("role").GetString());
        Assert.Equal("call_steer", messages[assistantIdx + 1].GetProperty("tool_call_id").GetString());
        Assert.Equal("user", messages[assistantIdx + 2].GetProperty("role").GetString());
        Assert.Equal("STEER-MID-TURN\nsecond line", messages[assistantIdx + 2].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Steering_WithStringPrompt_DuringActiveToolTurn_IsInjected()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_str", "shell", JsonSerializer.Serialize(new { command = "echo str" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("String steer done."));

        await h.SendAsync(PromptJson(4, sid, "start"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        var permId = perm.RootElement.GetProperty("id").GetRawText();

        await h.SendAsync(SteeringJson(101, sid, "PLAIN-STRING-STEER"));
        using var steerResp = await h.ReadUntilIdAsync(101);
        Assert.Equal("injected", steerResp.RootElement.GetProperty("result").GetProperty("outcome").GetString());

        await h.SendAsync(PermissionResponse(permId, "allow_once"));
        var res = await h.ReadPromptResultAsync(4);
        Assert.Equal("end_turn", res.StopReason);
        using var body = JsonDocument.Parse(h.ModelServer.Requests[1].Body);
        var steerMessages = body.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "user")
            .Select(m => m.GetProperty("content").GetString())
            .ToList();
        Assert.Contains("PLAIN-STRING-STEER", steerMessages);
    }

    [Fact]
    public async Task Steering_WhenIdle_ReturnsPromptRequired_AndDoesNotPersist()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();
        var file = SessionFile(h, sid);
        var before = LineCount(file);

        await h.SendAsync(SteeringJson(102, sid, "queued for next turn"));
        using (var resp = await h.ReadUntilIdAsync(102))
        {
            Assert.Equal("promptRequired", resp.RootElement.GetProperty("result").GetProperty("outcome").GetString());
        }

        await h.SendAsync(SteeringJson(103, sid, new[] { new { type = "text", text = "also queued" } }));
        using (var resp = await h.ReadUntilIdAsync(103))
        {
            Assert.Equal("promptRequired", resp.RootElement.GetProperty("result").GetProperty("outcome").GetString());
        }

        Assert.Equal(before, LineCount(file));
        Assert.DoesNotContain("queued for next turn", File.ReadAllText(file));
        Assert.DoesNotContain("also queued", File.ReadAllText(file));
        Assert.Empty(h.ModelServer.Requests);
    }

    [Fact]
    public async Task Steering_UnknownSession_EmptyOrMissingPrompt_ReturnsFailed()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        await h.SendAsync(SteeringJson(104, "no-such-session", "hello"));
        using (var resp = await h.ReadUntilIdAsync(104))
        {
            Assert.Equal("failed", resp.RootElement.GetProperty("result").GetProperty("outcome").GetString());
        }

        await h.SendAsync(SteeringJson(105, sid, "   "));
        using (var resp = await h.ReadUntilIdAsync(105))
        {
            Assert.Equal("failed", resp.RootElement.GetProperty("result").GetProperty("outcome").GetString());
        }

        await h.SendAsync(SteeringJson(106, sid, Array.Empty<object>()));
        using (var resp = await h.ReadUntilIdAsync(106))
        {
            Assert.Equal("failed", resp.RootElement.GetProperty("result").GetProperty("outcome").GetString());
        }

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":107,"method":"_session/steering","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}}}}""");
        using (var resp = await h.ReadUntilIdAsync(107))
        {
            Assert.Equal("failed", resp.RootElement.GetProperty("result").GetProperty("outcome").GetString());
        }

        await h.SendAsync(SteeringJson(108, sid, 42));
        using (var resp = await h.ReadUntilIdAsync(108))
        {
            Assert.Equal("failed", resp.RootElement.GetProperty("result").GetProperty("outcome").GetString());
        }

        Assert.Empty(h.ModelServer.Requests);
    }

    [Fact]
    public async Task Cancel_DiscardsQueuedSteer_NextTurnRequestIsClean()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_wait", "shell", JsonSerializer.Serialize(new { command = "echo wait" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("fresh turn answer"));

        await h.SendAsync(PromptJson(5, sid, "run wait"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");

        await h.SendAsync(SteeringJson(109, sid, "STALE-STEER-MUST-BE-DROPPED"));
        using (var steerResp = await h.ReadUntilIdAsync(109))
        {
            Assert.Equal("injected", steerResp.RootElement.GetProperty("result").GetProperty("outcome").GetString());
        }

        await h.SendAsync(CancelJson(sid));
        using (var cancelled = await h.ReadUntilIdAsync(5))
        {
            Assert.Equal("cancelled", cancelled.RootElement.GetProperty("result").GetProperty("stopReason").GetString());
        }

        await h.SendAsync(PromptJson(6, sid, "new turn"));
        var res = await h.ReadPromptResultAsync(6);
        Assert.Equal("fresh turn answer", res.Text);
        Assert.Equal("end_turn", res.StopReason);

        var lastBody = h.ModelServer.Requests[^1].Body;
        Assert.DoesNotContain("STALE-STEER-MUST-BE-DROPPED", lastBody);
        Assert.DoesNotContain("STALE-STEER-MUST-BE-DROPPED", File.ReadAllText(SessionFile(h, sid)));
    }

    [Fact]
    public async Task Steering_WhileFinalResponseInFlight_ReturnsPromptRequired_AndNeverLeaks()
    {
        // Direct SessionManager call with an HTTP handler that holds the model response open,
        // so steering deterministically lands while the final response is still in flight.
        var root = Path.Combine(Path.GetTempPath(), "w8-tests", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        var sessionRoot = Path.Combine(root, "sessions");
        var agentDir = Path.Combine(root, "omp-agent");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(sessionRoot);
        Directory.CreateDirectory(agentDir);

        var handler = new GatedHandler();
        var router = new ModelRouter(handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        TraceLogger? trace = null;
        try
        {
            var configPath = Path.Combine(root, "config.jsonc");
            File.WriteAllText(
                configPath,
                RealAcpHarness.DefaultConfig.Replace("{{BASE_URL}}", "http://127.0.0.1:1/v1", StringComparison.Ordinal));
            var loaded = ConfigLoader.Load(new ConfigLoadOptions(
                Cwd: work,
                OverlayPath: configPath,
                OmpAgentDir: agentDir,
                Env: new Dictionary<string, string>()));

            var processRunner = new Win32JobProcessRunner();
            var fileStore = new Win32AtomicFileStore();
            var imageCodec = new Win32WicImageCodec();
            var registry = new ToolRegistry();
            BuiltinTools.RegisterAll(registry, loaded.Config, processRunner, fileStore, imageCodec, new ManagedSearchEngine());
            trace = new TraceLogger(null);
            var services = new SessionServices
            {
                Dialect = new OrcaOmpDialect(),
                Config = loaded.Config,
                Catalog = loaded.Catalog,
                Compat = OmpCompatReader.Load(agentDir),
                Launch = new SessionLaunchContext(["acp"], [], null, null, null),
                Trace = trace,
                Router = router,
                BuiltinTools = registry,
                ProcessRunner = processRunner,
                ImageCodec = imageCodec,
                FileStore = fileStore,
                Permissions = loaded.Permissions,
                Shell = ShellResolver.Resolve(loaded.Config.Shell ?? new ShellConfig()),
                Skills = SkillLoader.Discover(loaded.Config.Skills ?? []),
                Commands = CommandLoader.Discover(loaded.Config.Commands ?? []),
                SessionRootOverride = sessionRoot,
            };
            await using var manager = new SessionManager(services);
            var peer = new JsonRpcPeer(
                new NdjsonTransport(new MemoryStream(), new MemoryStream(), trace),
                trace,
                manager.HandleRequestAsync,
                manager.HandleNotification);
            manager.AttachPeer(peer);

            var newResult = await manager.HandleRequestAsync(
                "session/new",
                JsonSerializer.SerializeToElement(new { cwd = work, mcpServers = Array.Empty<object>() }),
                cts.Token);
            var sid = newResult.GetProperty("sessionId").GetString()!;

            var promptTask = manager.HandleRequestAsync(
                "session/prompt",
                JsonSerializer.SerializeToElement(new
                {
                    sessionId = sid,
                    prompt = new[] { new { type = "text", text = "hello" } },
                }),
                cts.Token);
            await handler.RequestStarted.Task.WaitAsync(cts.Token);

            var steerResult = await manager.HandleRequestAsync(
                "_session/steering",
                JsonSerializer.SerializeToElement(new { sessionId = sid, prompt = "STEER-NEEDS-NEXT-TURN" }),
                cts.Token);
            Assert.Equal("promptRequired", steerResult.GetProperty("outcome").GetString());

            handler.Release();
            var promptResult = await promptTask.WaitAsync(cts.Token);
            Assert.Equal("end_turn", promptResult.GetProperty("stopReason").GetString());
            Assert.Single(handler.Bodies);
            Assert.DoesNotContain("STEER-NEEDS-NEXT-TURN", handler.Bodies[0]);

            // Next turn must not see the rejected steer either (handler release stays completed).
            var nextTask = manager.HandleRequestAsync(
                "session/prompt",
                JsonSerializer.SerializeToElement(new
                {
                    sessionId = sid,
                    prompt = new[] { new { type = "text", text = "next" } },
                }),
                cts.Token);
            var nextResult = await nextTask.WaitAsync(cts.Token);
            Assert.Equal("end_turn", nextResult.GetProperty("stopReason").GetString());
            Assert.Equal(2, handler.Bodies.Count);
            Assert.DoesNotContain("STEER-NEEDS-NEXT-TURN", handler.Bodies[1]);
        }
        finally
        {
            router.Dispose();
            trace?.Dispose();
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class GatedHandler : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        private readonly List<string> _bodies = [];
        private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Bodies
        {
            get
            {
                lock (_gate)
                {
                    return _bodies.ToList();
                }
            }
        }

        public void Release()
        {
            lock (_gate)
            {
                _release.TrySetResult();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            TaskCompletionSource release;
            lock (_gate)
            {
                _bodies.Add(body);
                release = _release;
            }

            RequestStarted.TrySetResult();
            await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(FakeModelServer.TextResponse("final answer"), Encoding.UTF8, "text/event-stream"),
            };
            return response;
        }
    }
}
