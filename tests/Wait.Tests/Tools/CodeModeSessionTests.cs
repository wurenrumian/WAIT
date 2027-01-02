using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Platform;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Tools.Skills;
using Wait.Cli.Transport;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class CodeModeSessionTests
{
    private const string AllowEverything = """
        [
          { "action": "read", "resource": "**", "effect": "allow" },
          { "action": "edit", "resource": "**", "effect": "allow" },
          { "action": "mcp", "resource": "**", "effect": "allow" }
        ]
        """;

    private const string ConfigTemplate = """
        {
          "model": "fake/test",
          "default_agent": "build",
          "agents": {
            "build": { "model": "fake/test" }
          },
          "providers": {
            "fake": { "api": "openai-completions", "baseUrl": "__BASE_URL__", "auth": "none" }
          },
          "models": {
            "fake/test": {
              "provider": "fake",
              "api": "openai-completions",
              "name": "Fake Test",
              "contextWindow": 200000,
              "maxOutput": 4096
            }
          },
          "permissions": __PERMISSIONS__,
          "mcp": { "servers": {} },
          "codeMode": __CODEMODE__
        }
        """;

    private static string BuildConfig(string permissionsJson = AllowEverything, string codeModeJson = """{"enabled": true}""") =>
        ConfigTemplate
            .Replace("__PERMISSIONS__", permissionsJson, StringComparison.Ordinal)
            .Replace("__CODEMODE__", codeModeJson, StringComparison.Ordinal);

    private sealed class FakeMcpTool : IMcpTool
    {
        public FakeMcpTool(string name)
        {
            Name = name;
            var slash = name.IndexOf('/');
            ServerName = slash > 0 ? name[..slash] : name;
            ToolName = slash > 0 && slash < name.Length - 1 ? name[(slash + 1)..] : string.Empty;
        }

        public string Name { get; }
        public string ServerName { get; }
        public string ToolName { get; }
        public int Calls { get; private set; }
        public string? LastArgsJson { get; private set; }
        public bool? LastHadSubToolCaller { get; private set; }
        public string Description => "Echoes the text argument back";
        public string ParametersJsonSchema =>
            """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""";
        public string PermissionAction => "mcp";
        public string PermissionResource(JsonElement arguments, string cwd) => Name;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
        {
            Calls++;
            LastArgsJson = invocation.Arguments.GetRawText();
            LastHadSubToolCaller = invocation.SubToolCaller is not null;
            var text = invocation.Arguments.TryGetProperty("text", out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString() ?? string.Empty
                : string.Empty;
            return Task.FromResult(new ToolResult("echo:" + text));
        }
    }

    private sealed class SessionHarness : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream _clientToServerWrite;
        private readonly AnonymousPipeClientStream _clientToServerRead;
        private readonly AnonymousPipeServerStream _serverToClientWrite;
        private readonly AnonymousPipeClientStream _serverToClientRead;
        private readonly StreamWriter _writer;
        private readonly StreamReader _reader;
        private readonly TraceLogger _trace;
        private readonly NdjsonTransport _transport;
        private readonly ModelRouter _router;
        private readonly SessionManager _sessions;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(20));
        private readonly Task _peerTask;
        private int _promptId = 3;

        public FakeModelServer ModelServer { get; }
        public string RootDirectory { get; }
        public string WorkDirectory { get; }
        public string SessionRoot { get; }
        public string SessionId { get; private set; } = string.Empty;

        private SessionHarness(
            FakeModelServer server,
            string root,
            string work,
            string sessionRoot,
            string configJson,
            IReadOnlyList<ITool>? extraTools)
        {
            ModelServer = server;
            RootDirectory = root;
            WorkDirectory = work;
            SessionRoot = sessionRoot;

            var configPath = Path.Combine(root, "config.jsonc");
            File.WriteAllText(configPath, configJson);
            var agentDir = Path.Combine(root, "omp-agent");
            Directory.CreateDirectory(agentDir);

            var result = ConfigLoader.Load(new ConfigLoadOptions(
                Cwd: work,
                OverlayPath: configPath,
                OmpAgentDir: agentDir,
                Env: new Dictionary<string, string>()));

            var dialect = new OrcaAcpDialect();
            var processRunner = PlatformServices.CreateProcessRunner();
            var fileStore = PlatformServices.CreateAtomicFileStore();
            var imageCodec = PlatformServices.CreateImageCodec();
            var searchEngine = PlatformServices.CreateSearchEngine();
            var registry = new ToolRegistry();
            BuiltinTools.RegisterAll(registry, result.Config, processRunner, fileStore, imageCodec, searchEngine);
            var shell = ShellResolver.Resolve(result.Config.Shell ?? new ShellConfig());

            _trace = new TraceLogger(null);
            _router = new ModelRouter();
            var services = new SessionServices
            {
                Dialect = dialect,
                Config = result.Config,
                Catalog = result.Catalog,
                Compat = OmpCompatReader.Load(agentDir),
                Trace = _trace,
                Router = _router,
                BuiltinTools = registry,
                ProcessRunner = processRunner,
                ImageCodec = imageCodec,
                FileStore = fileStore,
                Permissions = result.Permissions,
                Shell = shell,
                Skills = SkillLoader.Discover(result.Config.Skills ?? []),
                Commands = CommandLoader.Discover(result.Config.Commands ?? []),
                SessionRootOverride = sessionRoot,
                ExtraTools = extraTools,
            };
            _sessions = new SessionManager(services);

            _clientToServerWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            _clientToServerRead = new AnonymousPipeClientStream(PipeDirection.In, _clientToServerWrite.ClientSafePipeHandle);
            _serverToClientWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            _serverToClientRead = new AnonymousPipeClientStream(PipeDirection.In, _serverToClientWrite.ClientSafePipeHandle);

            var utf8 = new UTF8Encoding(false);
            _writer = new StreamWriter(_clientToServerWrite, utf8) { AutoFlush = true };
            _reader = new StreamReader(_serverToClientRead, utf8);

            _transport = new NdjsonTransport(_clientToServerRead, _serverToClientWrite, _trace);
            var peer = new JsonRpcPeer(_transport, _trace, _sessions.HandleRequestAsync, _sessions.HandleNotification);
            _sessions.AttachPeer(peer);
            _peerTask = Task.Run(() => peer.RunAsync(_cts.Token));
        }

        public static Task<SessionHarness> StartAsync(
            string configTemplate,
            IReadOnlyList<ITool>? extraTools = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "w8-codemode-tests", Guid.NewGuid().ToString("N"));
            var work = Path.Combine(root, "work");
            var sessionRoot = Path.Combine(root, "sessions");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(sessionRoot);

            var server = new FakeModelServer();
            var config = configTemplate.Replace("__BASE_URL__", server.BaseUrl, StringComparison.Ordinal);
            return Task.FromResult(new SessionHarness(server, root, work, sessionRoot, config, extraTools));
        }

        public async Task InitializeAsync()
        {
            await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
            await ReadUntilIdAsync(1);
            await SendAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "session/new",
                @params = new { cwd = WorkDirectory, mcpServers = Array.Empty<object>() },
            }));
            var response = await ReadUntilIdAsync(2);
            SessionId = response.GetProperty("result").GetProperty("sessionId").GetString()!;
        }

        public async Task<PromptResult> PromptAsync(string text)
        {
            var id = _promptId++;
            var updates = new List<JsonElement>();
            var permissionRequests = new List<JsonElement>();
            var chunks = new List<string>();

            await SendAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id,
                method = "session/prompt",
                @params = new
                {
                    sessionId = SessionId,
                    prompt = new[] { new { type = "text", text } },
                },
            }));

            while (true)
            {
                var root = await ReadRootAsync();
                if (root.TryGetProperty("id", out var idProp) &&
                    idProp.ValueKind == JsonValueKind.Number &&
                    idProp.GetInt32() == id)
                {
                    return new PromptResult(chunks, updates, permissionRequests, root);
                }

                if (!root.TryGetProperty("method", out var methodProp))
                {
                    continue;
                }

                var method = methodProp.GetString();
                if (method == "session/update")
                {
                    var update = root.GetProperty("params").GetProperty("update").Clone();
                    updates.Add(update);
                    if (update.TryGetProperty("sessionUpdate", out var sessionUpdate) &&
                        sessionUpdate.GetString() == "agent_message_chunk" &&
                        update.TryGetProperty("content", out var content) &&
                        content.TryGetProperty("text", out var textProp))
                    {
                        chunks.Add(textProp.GetString() ?? string.Empty);
                    }
                }
                else if (method == "session/request_permission" && root.TryGetProperty("id", out var requestId))
                {
                    permissionRequests.Add(root.GetProperty("params").GetProperty("toolCall").Clone());
                    await SendAsync(
                        "{\"jsonrpc\":\"2.0\",\"id\":" + requestId.GetRawText() +
                        ",\"result\":{\"outcome\":{\"outcome\":\"selected\",\"optionId\":\"allow_once\"}}}");
                }
            }
        }

        public string FilePath =>
            Directory.GetFiles(SessionRoot, "*.jsonl", SearchOption.AllDirectories).Single();

        private Task SendAsync(string line) => _writer.WriteLineAsync(line);

        private async Task<JsonElement> ReadRootAsync()
        {
            var line = await _reader.ReadLineAsync(_cts.Token);
            Assert.NotNull(line);
            using var doc = JsonDocument.Parse(line!);
            return doc.RootElement.Clone();
        }

        private async Task<JsonElement> ReadUntilIdAsync(int expectedId)
        {
            while (true)
            {
                var root = await ReadRootAsync();
                if (root.TryGetProperty("id", out var idProp) &&
                    idProp.ValueKind == JsonValueKind.Number &&
                    idProp.GetInt32() == expectedId)
                {
                    return root;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _sessions.DisposeAsync();
            }
            catch
            {
            }

            _router.Dispose();
            _writer.Dispose();
            _clientToServerWrite.Dispose();
            await _cts.CancelAsync();
            try
            {
                await _peerTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }

            await _transport.DisposeAsync();
            _reader.Dispose();
            _clientToServerRead.Dispose();
            _serverToClientWrite.Dispose();
            _serverToClientRead.Dispose();
            _trace.Dispose();
            _cts.Dispose();
            await ModelServer.DisposeAsync();
            try
            {
                Directory.Delete(RootDirectory, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed record PromptResult(
        List<string> Chunks,
        List<JsonElement> Updates,
        List<JsonElement> PermissionRequests,
        JsonElement Response)
    {
        public string Text => string.Concat(Chunks);

        public string? StopReason =>
            Response.TryGetProperty("result", out var result) && result.TryGetProperty("stopReason", out var stop)
                ? stop.GetString()
                : null;

        public string Error =>
            Response.TryGetProperty("error", out var error) ? error.GetRawText() : string.Empty;
    }

    private static List<string> ToolNamesInRequest(FakeModelServer.RecordedRequest request)
    {
        using var doc = JsonDocument.Parse(request.Body);
        if (!doc.RootElement.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return tools.EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString() ?? string.Empty)
            .ToList();
    }

    private static string UpdateText(JsonElement update)
    {
        if (update.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.Array &&
            content.GetArrayLength() > 0 &&
            content[0].TryGetProperty("content", out var block) &&
            block.TryGetProperty("text", out var text))
        {
            return text.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    private static string OuterToolOutput(PromptResult result, string callId) =>
        result.Updates
            .Where(u => u.GetProperty("sessionUpdate").GetString() == "tool_call_update" &&
                        u.TryGetProperty("toolCallId", out var id) && id.GetString() == callId &&
                        u.TryGetProperty("status", out var status) &&
                        status.GetString() is "completed" or "failed")
            .Select(UpdateText)
            .LastOrDefault() ?? string.Empty;

    [Fact]
    public async Task CodeModeEnabled_ExposesSearchAndExecuteInModelTools()
    {
        await using var harness = await SessionHarness.StartAsync(BuildConfig());
        await harness.InitializeAsync();
        harness.ModelServer.EnqueueSse(FakeModelServer.TextResponse("hello"));
        var result = await harness.PromptAsync("hi");
        Assert.True(string.IsNullOrEmpty(result.Error), result.Error);

        var names = ToolNamesInRequest(harness.ModelServer.Requests[0]);
        Assert.Contains("mcp_search", names);
        Assert.Contains("code_execute", names);
        Assert.Contains("read", names);
    }

    [Fact]
    public async Task CodeModeDisabled_DoesNotExposeCodeModeTools()
    {
        await using var harness = await SessionHarness.StartAsync(
            BuildConfig(codeModeJson: """{"enabled": false}"""));
        await harness.InitializeAsync();
        harness.ModelServer.EnqueueSse(FakeModelServer.TextResponse("hello"));
        var result = await harness.PromptAsync("hi");
        Assert.True(string.IsNullOrEmpty(result.Error), result.Error);

        var names = ToolNamesInRequest(harness.ModelServer.Requests[0]);
        Assert.DoesNotContain("mcp_search", names);
        Assert.DoesNotContain("code_execute", names);
        Assert.Contains("read", names);
    }

    [Fact]
    public async Task CodeModeAuto_NoDeferredMcpTools_DoesNotExposeCodeModeTools()
    {
        await using var harness = await SessionHarness.StartAsync(
            BuildConfig(codeModeJson: "{}"));
        await harness.InitializeAsync();
        harness.ModelServer.EnqueueSse(FakeModelServer.TextResponse("hello"));
        var result = await harness.PromptAsync("hi");
        Assert.True(string.IsNullOrEmpty(result.Error), result.Error);

        var names = ToolNamesInRequest(harness.ModelServer.Requests[0]);
        Assert.DoesNotContain("mcp_search", names);
        Assert.DoesNotContain("code_execute", names);
        Assert.Contains("read", names);
    }

    [Fact]
    public async Task CodeModeTargetsOtherThanMcp_StillRegistersTools()
    {
        await using var harness = await SessionHarness.StartAsync(
            BuildConfig(codeModeJson: """{"enabled": true, "targets": "builtin"}"""));
        await harness.InitializeAsync();
        harness.ModelServer.EnqueueSse(FakeModelServer.TextResponse("hello"));
        var result = await harness.PromptAsync("hi");
        Assert.True(string.IsNullOrEmpty(result.Error), result.Error);

        var names = ToolNamesInRequest(harness.ModelServer.Requests[0]);
        Assert.Contains("mcp_search", names);
        Assert.Contains("code_execute", names);
    }

    [Fact]
    public async Task CodeExecute_EndToEnd_CallsFakeMcpToolAndEmitsSubToolEvents()
    {
        var fake = new FakeMcpTool("fake-server/echo");
        await using var harness = await SessionHarness.StartAsync(BuildConfig(), [fake]);
        await harness.InitializeAsync();

        var code = """const out = mcp["fake-server"].echo({text: "hi"}); console.log("got:" + out);""";
        var arguments = JsonSerializer.Serialize(new { code });
        harness.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse("call_outer", "code_execute", arguments));
        harness.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done"));

        var result = await harness.PromptAsync("run code");

        Assert.True(string.IsNullOrEmpty(result.Error), result.Error);
        Assert.Equal("done", result.Text);
        Assert.Equal("end_turn", result.StopReason);
        Assert.Equal(1, fake.Calls);
        Assert.False(fake.LastHadSubToolCaller);
        Assert.Equal("""{"text":"hi"}""", fake.LastArgsJson);

        var subCall = Assert.Single(result.Updates, u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call" &&
            u.TryGetProperty("title", out var title) && title.GetString() == "mcp: fake-server/echo");
        var subId = subCall.GetProperty("toolCallId").GetString()!;
        Assert.Equal("other", subCall.GetProperty("kind").GetString());
        Assert.Equal("pending", subCall.GetProperty("status").GetString());

        Assert.Contains(result.Updates, u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call_update" &&
            u.TryGetProperty("toolCallId", out var id) && id.GetString() == subId &&
            u.TryGetProperty("status", out var status) && status.GetString() == "in_progress");

        var subCompleted = Assert.Single(result.Updates, u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call_update" &&
            u.TryGetProperty("toolCallId", out var id) && id.GetString() == subId &&
            u.TryGetProperty("status", out var status) && status.GetString() == "completed");
        Assert.Contains("echo:hi", UpdateText(subCompleted));

        var outerOutput = OuterToolOutput(result, "call_outer");
        Assert.Contains("got:echo:hi", outerOutput);

        // Only the outer tool call is persisted as tool_result so tool_use/tool_result pairing stays valid.
        var toolResults = SessionTestFile.ReadAllLines(harness.FilePath)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(root => root.TryGetProperty("type", out var type) &&
                           type.GetString() == "message" &&
                           root.TryGetProperty("role", out var role) &&
                           role.GetString() == "toolResult")
            .ToList();
        var persisted = Assert.Single(toolResults);
        Assert.Equal("call_outer", persisted.GetProperty("toolCallId").GetString());
    }

    [Fact]
    public async Task CodeExecute_SubToolPermissionAsk_InvokesHostCallbackForOuterAndSubCalls()
    {
        var fake = new FakeMcpTool("fake-server/echo");
        const string askPermissions = """
            [
              { "action": "read", "resource": "**", "effect": "allow" },
              { "action": "execute", "resource": "*", "effect": "ask" },
              { "action": "mcp", "resource": "**", "effect": "ask" }
            ]
            """;
        await using var harness = await SessionHarness.StartAsync(
            BuildConfig(permissionsJson: askPermissions),
            [fake]);
        await harness.InitializeAsync();

        var code = """console.log(mcp["fake-server"].echo({text: "ask"}));""";
        harness.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_outer",
            "code_execute",
            JsonSerializer.Serialize(new { code })));
        harness.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done"));

        var result = await harness.PromptAsync("run code");

        Assert.True(string.IsNullOrEmpty(result.Error), result.Error);
        Assert.Equal(2, result.PermissionRequests.Count);
        Assert.Contains("code_execute", result.PermissionRequests[0].GetProperty("title").GetString());
        Assert.Equal("mcp: fake-server/echo", result.PermissionRequests[1].GetProperty("title").GetString());
        Assert.Equal(1, fake.Calls);
        Assert.Contains("echo:ask", OuterToolOutput(result, "call_outer"));
    }

    [Fact]
    public async Task CodeExecute_SubToolPermissionDenied_FailsOuterWithoutCallingTool()
    {
        var fake = new FakeMcpTool("fake-server/echo");
        const string allowOuterDenySub = """
            [
              { "action": "execute", "resource": "*", "effect": "allow" },
              { "action": "mcp", "resource": "**", "effect": "deny" }
            ]
            """;
        await using var harness = await SessionHarness.StartAsync(
            BuildConfig(permissionsJson: allowOuterDenySub),
            [fake]);
        await harness.InitializeAsync();

        var code = """console.log(mcp["fake-server"].echo({text: "no"}));""";
        harness.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_outer",
            "code_execute",
            JsonSerializer.Serialize(new { code })));
        harness.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done"));

        var result = await harness.PromptAsync("run code");

        Assert.True(string.IsNullOrEmpty(result.Error), result.Error);
        Assert.Empty(result.PermissionRequests);
        Assert.Equal(0, fake.Calls);
        var outerOutput = OuterToolOutput(result, "call_outer");
        Assert.Contains("Permission denied: mcp fake-server/echo", outerOutput);
        Assert.Contains("[code error]", outerOutput);
        Assert.Contains(result.Updates, u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call_update" &&
            u.TryGetProperty("status", out var status) && status.GetString() == "failed" &&
            u.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.Array && content.GetArrayLength() > 0 &&
            content[0].GetProperty("content").GetProperty("text").GetString()!.Contains("Permission denied"));
    }

    [Fact]
    public async Task McpSearch_EndToEnd_ReturnsMatchingMcpTool()
    {
        var fake = new FakeMcpTool("fake-server/echo");
        await using var harness = await SessionHarness.StartAsync(BuildConfig(), [fake]);
        await harness.InitializeAsync();

        harness.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_search",
            "mcp_search",
            """{"query":"echo"}"""));
        harness.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done"));

        var result = await harness.PromptAsync("find tools");

        Assert.True(string.IsNullOrEmpty(result.Error), result.Error);
        var output = OuterToolOutput(result, "call_search");
        Assert.Contains("fake-server/echo", output);
        Assert.Contains("\"text\"", output);
    }
}
