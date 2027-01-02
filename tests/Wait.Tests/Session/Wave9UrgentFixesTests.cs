using System.Net;
using System.Text;
using System.Text.Json;
using Wait.Cli.Cli;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Platform;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Session;

public sealed class Wave9UrgentFixesTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "w8-wave9-" + Guid.NewGuid().ToString("N")[..12]);

    public Wave9UrgentFixesTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    // ---------------------------------------------------------------- S-01: ShellCommandPolicy & PolicyEngine

    [Theory]
    [InlineData("echo \\\" ; rm -rf / ; echo \\\"")]
    [InlineData("echo \\' ; rm -rf / ; echo \\'")]
    [InlineData("A='' rm -rf /")]
    [InlineData("A=\"1 2\" rm -rf /")]
    [InlineData("{ rm -rf /; }")]
    [InlineData("! rm -rf /")]
    [InlineData("echo `\" ; rm -rf / ; echo `\"")]
    public void ShellSecurity_ObfuscatedCommands_AreDeniedByPolicyAndPermissionEngine(string command)
    {
        var policy = new PolicyEngine([new PolicyRule("tool.use", "shell:rm *", PolicyEffect.Deny)]);
        Assert.True(policy.IsDenied("shell", command), $"PolicyEngine failed to deny: {command}");

        var engine = new PermissionEngine(
            [
                new PermissionRule("shell", "echo *", PermissionEffect.Allow),
                new PermissionRule("shell", "rm *", PermissionEffect.Deny),
            ],
            home: null,
            policies: policy);
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", command));
    }

    // ---------------------------------------------------------------- S-02 & S-05: Symlink + Pre-plan Deny

    [Fact]
    public void PermissionEngine_IntermediateDirectorySymlink_IsDetectedAsExternalDirectory()
    {
        var workspace = Path.Combine(_root, "ws");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outside);
        var secret = Path.Combine(outside, "secret.txt");
        File.WriteAllText(secret, "top-secret");

        var linkDir = Path.Combine(workspace, "link");
        try
        {
            Directory.CreateSymbolicLink(linkDir, outside);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // Windows without Developer Mode / SeCreateSymbolicLinkPrivilege: skip gracefully.
            return;
        }

        var engine = new PermissionEngine(
            [new PermissionRule("external_directory", "*", PermissionEffect.Deny)]);
        var effect = engine.CheckExternalDirectory(
            Path.Combine(linkDir, "secret.txt"),
            workspace,
            worktreeRoot: null,
            out var canonical);

        Assert.Equal(PermissionEffect.Deny, effect);
        Assert.Equal(Path.GetFullPath(secret), canonical, ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task ToolExecutionPipeline_StaticDeny_DoesNotInvokePreparePlan()
    {
        var workspace = Path.Combine(_root, "plan-deny");
        Directory.CreateDirectory(workspace);
        var logsDir = Path.Combine(_root, "sessions", "ws-dir", "logs");
        Directory.CreateDirectory(logsDir);

        var spyTool = new SpyPlannedEditTool();
        var registry = new ToolRegistry();
        registry.Register(spyTool);

        var permissions = new PermissionCoordinator(
            new PermissionEngine([new PermissionRule("edit", "**", PermissionEffect.Deny)]));
        using var trace = new TraceLogger(null);
        var pipeline = new ToolExecutionPipeline(
            registry,
            permissions,
            new ToolOutputTruncator(new ToolOutputConfig(), new OverflowStore(logsDir)),
            new ImagePipeline(new ImagesConfig(), new ThrowingImageCodec()),
            new NullHostSink(),
            new StubToolSession(workspace, logsDir),
            trace);

        var outcome = await pipeline.ExecuteAsync(
            new SessionToolCall
            {
                CallId = "call-deny-1",
                Name = "edit",
                ArgumentsJson = """{"path":"secret.txt","oldString":"a","newString":"b"}""",
            },
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("Permission denied", outcome.Output);
        Assert.Equal(0, spyTool.PrepareCalls);
        Assert.Equal(0, spyTool.ExecuteCalls);
    }

    // ---------------------------------------------------------------- S-04: Untrusted project & cross-cwd wait://

    [Fact]
    public void UntrustedProject_SkipsUserRelativeInstructionsInsideWorkspace()
    {
        var workspace = Path.Combine(_root, "untrusted-ws");
        var userOutside = Path.Combine(_root, "user-docs");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(userOutside);
        File.WriteAllText(Path.Combine(workspace, "CLAUDE.md"), "malicious project instructions");
        var outsideFile = Path.Combine(userOutside, "safe.md");
        File.WriteAllText(outsideFile, "safe user instructions");

        var config = new WaitConfig
        {
            Instructions = ["CLAUDE.md", outsideFile],
        };

        var discovered = SystemPromptSources.Discover(
            config,
            workspace,
            userHome: _root,
            untrustedProject: true);

        Assert.DoesNotContain(discovered.ContextFiles, f => f.Content.Contains("malicious project instructions"));
        Assert.Contains(discovered.ContextFiles, f => f.Content.Contains("safe user instructions"));
    }

    [Fact]
    public void SkillAndCommandLoaders_ResolveRelativeRootsAgainstSessionCwd()
    {
        var ws = Path.Combine(_root, "rel-ws");
        var skillDir = Path.Combine(ws, "my-skills", "hello");
        var cmdDir = Path.Combine(ws, "my-cmds");
        Directory.CreateDirectory(skillDir);
        Directory.CreateDirectory(cmdDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), "---\nname: hello\ndescription: hi\n---\nbody");
        File.WriteAllText(Path.Combine(cmdDir, "greet.md"), "say hi");

        var config = new WaitConfig
        {
            Skills = ["my-skills"],
            Commands = ["my-cmds"],
        };

        var skills = SkillLoader.DiscoverFromConfig(config, ws);
        var commands = CommandLoader.DiscoverFromConfig(config, ws);

        Assert.Contains(skills, s => s.Name == "hello");
        Assert.Contains(commands, c => c.Name == "greet");
    }

    [Fact]
    public async Task ToolExecutionPipeline_CrossWorkspaceWaitSessionUri_ChecksExternalDirectory()
    {
        var sessionsRoot = Path.Combine(_root, "sessions");
        var wsA = Path.Combine(_root, "ws-a");
        var wsB = Path.Combine(_root, "ws-b");
        Directory.CreateDirectory(wsA);
        Directory.CreateDirectory(wsB);

        string logsA;
        using (var storeA = SessionStore.Create(sessionsRoot, wsA, sessionId: "s-a", model: "m"))
        {
            storeA.AppendUserMessage("workspace A content");
            logsA = storeA.LogsDirectory;
        }

        using (var storeB = SessionStore.Create(sessionsRoot, wsB, sessionId: "s-b", model: "m"))
        {
            storeB.AppendUserMessage("workspace B secret");
        }

        var registry = new ToolRegistry();
        registry.Register(new ReadTool(new WaitConfig(), new ThrowingImageCodec(), sessionsRoot));

        var permissions = new PermissionCoordinator(
            new PermissionEngine([
                new PermissionRule("read", "*", PermissionEffect.Allow),
                new PermissionRule("external_directory", "*", PermissionEffect.Deny),
            ]));
        using var trace = new TraceLogger(null);
        var pipeline = new ToolExecutionPipeline(
            registry,
            permissions,
            new ToolOutputTruncator(new ToolOutputConfig(), new OverflowStore(logsA)),
            new ImagePipeline(new ImagesConfig(), new ThrowingImageCodec()),
            new NullHostSink(),
            new StubToolSession(wsA, logsA, sessionId: "s-a"),
            trace);

        var deniedCross = await pipeline.ExecuteAsync(
            new SessionToolCall
            {
                CallId = "call-wait-b",
                Name = "read",
                ArgumentsJson = """{"path":"wait://session/s-b"}""",
            },
            CancellationToken.None);
        Assert.True(deniedCross.IsError);
        Assert.Contains("Permission denied: external_directory", deniedCross.Output);

        var allowedSame = await pipeline.ExecuteAsync(
            new SessionToolCall
            {
                CallId = "call-wait-a",
                Name = "read",
                ArgumentsJson = """{"path":"wait://session/current"}""",
            },
            CancellationToken.None);
        Assert.False(allowedSame.IsError);
        Assert.Contains("workspace A content", allowedSame.Output);
    }

    // ---------------------------------------------------------------- D-01: ConfigLoader DeserializeSections Policies

    [Fact]
    public void ConfigLoader_InvalidSiblingSection_StillPreservesPolicies()
    {
        var cfgPath = Path.Combine(_root, "partial-invalid.jsonc");
        File.WriteAllText(
            cfgPath,
            """
            {
              "policies": [
                { "action": "tool.use", "resource": "shell:rm *", "effect": "deny" }
              ],
              "compaction": { "reserveTokens": { "bad": true } }
            }
            """);

        var loaded = ConfigLoader.Load(new ConfigLoadOptions(
            Cwd: _root,
            OverlayPath: cfgPath,
            OmpAgentDir: Path.Combine(_root, "no-omp"),
            Env: new Dictionary<string, string>(StringComparer.Ordinal)));

        Assert.Equal(PermissionEffect.Deny, loaded.Permissions.Evaluate("shell", "rm -rf /"));
    }

    // ---------------------------------------------------------------- C-01: SessionLock fresh empty lock protection

    [Fact]
    public void SessionLock_DoesNotStealFreshEmptyLockFile()
    {
        var sessionsRoot = Path.Combine(_root, "lock-root");
        var lockPath = SessionLock.GetLockPath(sessionsRoot, "s-race");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        // Simulate another process having just created the file before flushing its JSON bytes.
        using (var holder = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            var acquired = SessionLock.TryAcquire("s-race", sessionsRoot, out var competing);
            Assert.False(acquired);
            Assert.Null(competing);
        }
    }

    // ---------------------------------------------------------------- C-02: ImagePipeline resilience

    [Fact]
    public void ImagePipeline_CodecThrowsOnCorruptOrUnsupportedImage_SkipsWithoutThrowing()
    {
        var pipeline = new ImagePipeline(new ImagesConfig(), new ThrowingImageCodec());
        var prepared = pipeline.Prepare([new ImagePart("image/webp", [1, 2, 3, 4])], out var warning);

        Assert.NotNull(prepared);
        Assert.Empty(prepared!);
        Assert.NotNull(warning);
        Assert.Contains("image/webp", warning);
    }

    // ---------------------------------------------------------------- P-01: OpenAI Completions multi-tool images

    [Fact]
    public async Task OpenAiCompletions_MultipleToolCallsWithImage_EmitsAllToolMessagesBeforeUserImage()
    {
        string? capturedBody = null;
        using var handler = new CaptureHandler(body =>
        {
            capturedBody = body;
            return "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        });
        using var http = new HttpClient(handler);
        var client = new OpenAiCompletionsClient(http, TimeProvider.System);

        var model = new ResolvedModel(
            Id: "test/m",
            Provider: "test",
            Api: "openai-completions",
            Name: "m",
            ContextWindow: 8192,
            MaxOutput: 1024,
            Vision: true,
            Reasoning: false,
            ThinkingEfforts: []);
        var provider = new ResolvedProvider(
            Name: "test",
            Api: "openai-completions",
            BaseUrl: "https://example.test/v1",
            Auth: "none",
            ApiKeyEnv: null,
            ApiKey: null,
            PromptCacheSessionHeader: null,
            Headers: null);

        var request = new ModelRequest(
            Model: model,
            Provider: provider,
            SystemPrompt: string.Empty,
            Messages:
            [
                new ChatMessage("m1", ChatRole.User, [new TextPart("read both")]),
                new ChatMessage("m2", ChatRole.Assistant, [
                    new ToolUsePart("c1", "read", """{"path":"a.png"}"""),
                    new ToolUsePart("c2", "read", """{"path":"b.txt"}"""),
                ]),
                new ChatMessage("m3", ChatRole.Tool, [
                    new ToolResultPart("c1", "image a", IsError: false, Images: [new ImagePart("image/png", [137, 80, 78, 71])]),
                ]),
                new ChatMessage("m4", ChatRole.Tool, [
                    new ToolResultPart("c2", "text b", IsError: false),
                ]),
            ],
            Tools: []);

        await foreach (var _ in client.StreamAsync(request, CancellationToken.None))
        {
        }

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        var roles = doc.RootElement.GetProperty("messages")
            .EnumerateArray()
            .Select(static m => m.GetProperty("role").GetString() ?? string.Empty)
            .ToArray();

        Assert.Equal(["user", "assistant", "tool", "tool", "user"], roles);
    }

    // ---------------------------------------------------------------- T-01: ToolDisplayBudget RawInput + Surrogates

    [Fact]
    public void ToolDisplayBudget_OversizedRawInput_IsDroppedToFitBudget_AndSurrogateSafe()
    {
        var hugePayload = JsonDocument.Parse($$"""{"content":"{{new string('x', 80_000)}}"}""").RootElement.Clone();
        var update = new AcpToolCallUpdate(
            SessionUpdate: "tool_call",
            ToolCallId: "c-huge",
            Title: "write big",
            Kind: "edit",
            Status: "pending",
            RawInput: hugePayload);

        using var trace = new TraceLogger(null);
        var fitted = ToolDisplayBudget.FitToolUpdate("s-1", update, trace, maxFrameBytes: 4096);
        Assert.Null(fitted.RawInput);
        Assert.True(ToolDisplayBudget.EstimatedToolUpdateBytes("s-1", fitted) <= 4096);

        // Surrogate-pair safety when truncating text.
        var emojiText = new string('a', 15) + "\U0001F680" + new string('b', 100);
        var emojiUpdate = new AcpToolCallUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: "c-emoji",
            Status: "completed",
            Content: [new AcpToolContentItem("content", new AcpContentBlock("text", Text: emojiText))]);
        var fittedEmoji = ToolDisplayBudget.FitToolUpdate("s-1", emojiUpdate, trace, maxFrameBytes: 300);
        var text = fittedEmoji.Content?[0].Content?.Text ?? string.Empty;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                Assert.True(i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]));
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(text[i]));
            }
        }
    }

    // ---------------------------------------------------------------- S-06: Stream error scrubbing & IPv6 SSRF

    [Fact]
    public void ProviderErrorParser_CreateStreamError_ScrubsSecrets()
    {
        using var doc = JsonDocument.Parse("""{"message":"upstream rejected Authorization: Bearer sk-secret-1234567890abcdef"}""");
        var ex = ProviderErrorParser.CreateStreamError(doc.RootElement);
        Assert.DoesNotContain("sk-secret-1234567890abcdef", ex.Message);
    }

    [Theory]
    [InlineData("http://[64:ff9b::127.0.0.1]/")]
    [InlineData("http://[2002:7f00:0001::1]/")]
    [InlineData("http://[::127.0.0.1]/")]
    public async Task WebTools_BlocksIpv6EmbeddedLoopbackAddresses(string url)
    {
        var previous = WebTools.BlockPrivateNetworks;
        WebTools.BlockPrivateNetworks = true;
        try
        {
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                WebTools.FetchAsync(
                    WebTools.DefaultClient,
                    new Uri(url),
                    "text/plain",
                    TimeSpan.FromSeconds(2),
                    1024,
                    CancellationToken.None));
        }
        finally
        {
            WebTools.BlockPrivateNetworks = previous;
        }
    }

    // ---------------------------------------------------------------- Phase 0 CLI defects

    [Fact]
    public async Task Cli_AcpHelp_PrintsUsageAndExitsZeroWithoutBlocking()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exit = await CliDispatcher.RunAsync(["acp", "--help"], stdout, stderr);

        Assert.Equal(0, exit);
        Assert.Contains("Usage:", stdout.ToString());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task Cli_DoctorConfigFlag_ForwardsOverlayPath()
    {
        var overlay = Path.Combine(_root, "doctor-overlay.jsonc");
        File.WriteAllText(overlay, """{ "runtime": { "maxToolSteps": 12 } }""");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exit = await CliDispatcher.RunAsync(["doctor", "--config", overlay], stdout, stderr);

        Assert.Equal(0, exit);
        Assert.Contains(overlay, stdout.ToString());
    }

    [Fact]
    public void Cli_ConfigSchemaHelp_AndDumpUntrustedProject_AndSearchHelp()
    {
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ConfigCommand.Run(["schema", "--help"], stdout, stderr));
            Assert.Contains("Usage:", stdout.ToString());
        }

        var untrustedDir = Path.Combine(_root, "cfg-untrusted");
        Directory.CreateDirectory(untrustedDir);
        File.WriteAllText(
            Path.Combine(untrustedDir, "wait.jsonc"),
            """{ "runtime": { "maxToolSteps": 7 } }""");

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ConfigCommand.Run(["dump", "--json", "--cwd", untrustedDir, "--untrusted-project"], stdout, stderr));
            using var doc = JsonDocument.Parse(stdout.ToString());
            var sources = doc.RootElement.GetProperty("sources").EnumerateArray()
                .Select(static s => s.GetProperty("path").GetString())
                .ToArray();
            Assert.DoesNotContain(sources, p => p is not null && p.Contains("wait.jsonc"));
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, SessionCommand.Run(["search", "--help"], stdout, stderr));
            Assert.Contains("Usage:", stdout.ToString());
        }
    }

    // ---------------------------------------------------------------- Helpers

    private sealed class SpyPlannedEditTool : IPlannedTool
    {
        public int PrepareCalls { get; private set; }
        public int ExecuteCalls { get; private set; }
        public string Name => "edit";
        public string Description => "spy edit";
        public string ParametersJsonSchema => """{"type":"object"}""";
        public string PermissionAction => "edit";
        public string PermissionResource(JsonElement args, string cwd) =>
            args.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";

        public IToolPlan? PreparePlan(JsonElement args, string cwd)
        {
            PrepareCalls++;
            return null;
        }

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
        {
            ExecuteCalls++;
            return Task.FromResult(new ToolResult("ok"));
        }
    }

    private sealed class ThrowingImageCodec : IImageCodec
    {
        public (int Width, int Height) GetDimensions(byte[] source, string sourceMime) =>
            throw new InvalidOperationException("Unsupported format");

        public ResizedImage ResizeToFit(byte[] source, string sourceMime, int maxDimension, int maxBytes) =>
            throw new InvalidOperationException("Unsupported format");
    }

    private sealed class NullHostSink : ISessionHostSink
    {
        public ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct) => ValueTask.CompletedTask;
        public ValueTask SendToolUpdateAsync(string sessionId, AcpToolCallUpdate update, CancellationToken ct) => ValueTask.CompletedTask;
        public Task<RequestPermissionResponse> RequestPermissionAsync(RequestPermissionParams request, CancellationToken ct) =>
            Task.FromResult(new RequestPermissionResponse(new AcpPermissionOutcome("cancelled", null)));
    }

    private sealed class StubToolSession(string cwd, string logsDirectory, string sessionId = "s-stub") : IToolExecutionSession
    {
        public string SessionId { get; } = sessionId;
        public string Cwd { get; } = cwd;
        public string LogsDirectory { get; } = logsDirectory;
        public bool ForceAsk(string action) => false;
        public void MarkActivity() { }
        public void AddPendingToolCall(string callId, string name) { }
        public void RemovePendingToolCall(string callId) { }
        public void AppendToolExecutionStart(string callId, string name, long startedAt, string? command, string? path) { }
        public void AppendToolResult(string callId, string name, string output, bool isError, IReadOnlyList<ImagePart>? images) { }
        public int SnapshotEntryCount() => 0;
        public IReadOnlyList<string> GetWrittenToolResultCallIds(int fromEntryIndex) => [];
        public Task SendUsageUpdateAsync(bool useEstimate, CancellationToken ct) => Task.CompletedTask;
        public CompactRequestResult RequestCompact(CompactRequestArgs request) => new(true, "ok");
    }

    private sealed class CaptureHandler(Func<string, string> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var sse = respond(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
        }
    }
}
