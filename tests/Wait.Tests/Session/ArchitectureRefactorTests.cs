using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Platform;
using Wait.Cli.Providers;
using Wait.Cli.Runtime;
using Wait.Cli.Server;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Transport;
using Wait.Tests.Platform;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ArchitectureRefactorTests
{
    [Fact]
    public void ConfigLoader_ToolProgressPreviewMaxBytesZero_IsPreserved_AndModelIdAllowed()
    {
        using var temp = new TempDirectory("w8-arch-cfg-");
        var cfgPath = Path.Combine(temp.Root, "config.jsonc");
        File.WriteAllText(cfgPath, """
        {
          "runtime": {
            "toolProgress": { "preview": true, "previewMaxBytes": 0 }
          },
          "models": {
            "custom": { "id": "custom-id", "provider": "p", "api": "openai-responses" }
          }
        }
        """);

        var loaded = ConfigLoader.Load(new ConfigLoadOptions(
            Cwd: temp.Root,
            OverlayPath: cfgPath,
            OmpAgentDir: Path.Combine(temp.Root, "no-omp")));

        Assert.Equal(0, loaded.Config.Runtime!.ToolProgress.PreviewMaxBytes);
        Assert.DoesNotContain(loaded.Warnings, static w => w.Contains("unknown key 'id'", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ConfigLoader_LoadWithTrusted_SinglePassExcludesProjectSubagentEnablement()
    {
        using var temp = new TempDirectory("w8-arch-trusted-");
        var projectCfg = Path.Combine(temp.Root, "wait.jsonc");
        File.WriteAllText(projectCfg, """
        {
          "runtime": {
            "subagents": { "enabled": true, "allowedAgents": ["evil"] }
          },
          "agents": {
            "evil": { "mode": "subagent", "prompt": "project injected" }
          }
        }
        """);

        var (effective, trusted) = ConfigLoader.LoadWithTrusted(new ConfigLoadOptions(
            Cwd: temp.Root,
            OmpAgentDir: Path.Combine(temp.Root, "no-omp"),
            PreloadedCompat: new OmpCompatSnapshot(null, null, [], [], new Dictionary<string, OmpMcpEntry>())));

        Assert.True(effective.Config.Runtime?.Subagents?.Enabled);
        Assert.NotNull(trusted);
        Assert.False(trusted!.Config.Runtime?.Subagents?.Enabled ?? false);
        var policy = SubagentPolicy.Build(effective, trusted);
        Assert.Null(policy);
    }

    [Fact]
    public void PolicyEngine_TrailingSpaceWildcard_OnlyAppliesToShellAction()
    {
        var policy = new PolicyEngine(
            [
                new PolicyRule("tool.use", "shell:git push *", PolicyEffect.Deny),
                new PolicyRule("tool.use", "read:notes *", PolicyEffect.Deny),
            ],
            null);

        Assert.True(policy.IsDenied("shell", "git push"));
        Assert.True(policy.IsDenied("shell", "git push origin main"));
        Assert.False(policy.IsDenied("read", "notes"));
        Assert.True(policy.IsDenied("read", "notes extra"));
    }

    [Fact]
    public async Task PermissionCoordinator_SubagentAllowAlways_DoesNotAutoApproveOtherRoles()
    {
        using var temp = new TempDirectory("w8-arch-perm-");
        var storePath = Path.Combine(temp.Root, "always-allow.json");
        var engine = new PermissionEngine([new PermissionRule("subagent", "*", PermissionEffect.Ask)]);
        var coordinator = new PermissionCoordinator(
            engine,
            new AlwaysAllowStore(temp.Root, storePath, new AtomicFileStore(), trace: null));

        var prompts = new List<string>();
        Task<PermissionChoice> AskHost(ToolApprovalRequest req, CancellationToken _)
        {
            prompts.Add(req.Call.Title);
            return Task.FromResult(PermissionChoice.AllowAlways);
        }

        var scoutReq = new ToolApprovalRequest("s1", new ToolCallInfo("c1", "task: scout", ToolKinds.Other, default));
        var reviewerReq = new ToolApprovalRequest("s1", new ToolCallInfo("c2", "task: reviewer", ToolKinds.Other, default));

        var first = await coordinator.AuthorizeAsync("subagent", "scout", "task:scout", scoutReq, AskHost, CancellationToken.None);
        var secondScout = await coordinator.AuthorizeAsync("subagent", "scout", "task:scout", scoutReq, AskHost, CancellationToken.None);
        var reviewer = await coordinator.AuthorizeAsync("subagent", "reviewer", "task:reviewer", reviewerReq, AskHost, CancellationToken.None);

        Assert.Equal(PermissionOutcomeKind.Allow, first);
        Assert.Equal(PermissionOutcomeKind.Allow, secondScout);
        Assert.Equal(PermissionOutcomeKind.Allow, reviewer);
        Assert.Equal(["task: scout", "task: reviewer"], prompts);
    }

    [Fact]
    public async Task ToolExecutionPipeline_AuthorizableTool_DenialNeverEmitsRunningOrRecordsStart()
    {
        using var temp = new TempDirectory("w8-arch-pipe-");
        var logs = Path.Combine(temp.Root, "logs");
        Directory.CreateDirectory(logs);

        var updates = new List<ToolUpdate>();
        var host = new RecordingToolHost(updates);
        var session = new RecordingExecutionSession(temp.Root, logs);
        var registry = new ToolRegistry();
        registry.Register(new DenyingAuthorizableTool());

        var pipeline = new ToolExecutionPipeline(
            registry,
            new PermissionCoordinator(new PermissionEngine(PermissionEngine.BasePolicy)),
            new ToolOutputTruncator(new ToolOutputConfig(), new OverflowStore(logs)),
            new ImagePipeline(new ImagesConfig(), new FakeImageCodec()),
            host,
            session,
            new TraceLogger(null));

        var result = await pipeline.ExecuteAsync(
            new SessionToolCall { CallId = "call_deny", Name = "auth_tool", ArgumentsJson = "{}" },
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal(0, session.StartCount);
        Assert.DoesNotContain(updates, static u => u.Status == "in_progress");
        Assert.Equal(["pending", "failed"], updates.Select(static u => u.Status).ToArray());
    }

    [Fact]
    public async Task SubagentScheduler_RoundRobin_RotatesAcrossSessionsNotWaiters()
    {
        var scheduler = new SubagentScheduler(globalLimit: 1);
        var hold = await scheduler.AcquireAsync("holder", sessionLimit: 1, CancellationToken.None);

        var order = new List<string>();
        var a1 = scheduler.AcquireAsync("session-a", sessionLimit: 4, CancellationToken.None).AsTask();
        var a2 = scheduler.AcquireAsync("session-a", sessionLimit: 4, CancellationToken.None).AsTask();
        var b1 = scheduler.AcquireAsync("session-b", sessionLimit: 4, CancellationToken.None).AsTask();

        await hold.DisposeAsync();
        var lease1 = await a1.WaitAsync(TimeSpan.FromSeconds(5));
        order.Add("a1");
        await lease1.DisposeAsync();

        // After session-a receives a turn, session-b must be next ahead of session-a's second waiter.
        var winner = await Task.WhenAny(a2, b1).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(b1, winner);
        order.Add("b1");
        await (await b1).DisposeAsync();
        var lease3 = await a2.WaitAsync(TimeSpan.FromSeconds(5));
        order.Add("a2");
        await lease3.DisposeAsync();

        Assert.Equal(["a1", "b1", "a2"], order);
    }

    [Fact]
    public async Task RunSupervisor_SessionScopedRun_SurvivesEndTurn_AndQueuesInbox()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = new RunSupervisor(
            "s-detached",
            async (ctx, ct) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                return new SubagentOutcome(true, Summary: "detached ok");
            },
            new SubagentsConfig { Enabled = true, MaxConcurrent = 2, MaxRunsPerTurn = 4, TimeoutMs = 30_000 },
            new SubagentScheduler(4));

        supervisor.BeginTurn(CancellationToken.None);
        var receipt = supervisor.StartBatch([
            new RunRequest("bg", "scout", "payload", Kind: "shell", Lifetime: RunLifetime.SessionScoped),
        ]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Ending the turn must NOT cancel or remove a SessionScoped run.
        await supervisor.EndTurnAsync(TimeSpan.FromMilliseconds(50));
        var runningSnapshot = supervisor.GetSnapshot(receipt.RunIds[0]);
        Assert.NotNull(runningSnapshot);
        Assert.Equal("shell", runningSnapshot!.Kind);
        Assert.False(runningSnapshot.IsTerminal);

        release.TrySetResult();
        var results = await supervisor.WaitAsync(receipt.RunIds, waitAny: false, CancellationToken.None);
        Assert.Equal(RunState.Completed, results[0].State);
        var inbox = supervisor.DrainCompletedInbox();
        var delivered = Assert.Single(inbox);
        Assert.Equal(receipt.RunIds[0], delivered.RunId);
        Assert.Equal("detached ok", delivered.Summary);
    }

    [Fact]
    public async Task WaitControlClient_TruncatedSseStream_ThrowsStreamTruncated()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = Task.Run(async () =>
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                using var stream = tcp.GetStream();
                var buf = new byte[4096];
                _ = await stream.ReadAsync(buf);
                var payload =
                    "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n" +
                    "event: text_delta\ndata: {\"seq\":1,\"sessionId\":\"s1\",\"type\":\"text_delta\",\"text\":\"partial\"}\n\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(payload));
                await stream.FlushAsync();
            });

            using var client = new WaitControlClient($"http://127.0.0.1:{port}");
            var ex = await Assert.ThrowsAsync<RuntimeControlException>(() =>
                client.StreamPromptAsync("s1", new PromptRequestDto { Prompt = "hi" }, null, null, CancellationToken.None));
            Assert.Equal("stream_truncated", ex.Code);
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ReadTool_ReadSkill_UsesInvocationCwd()
    {
        using var temp = new TempDirectory("w8-arch-skill-");
        var skillDir = Path.Combine(temp.Root, "my-skills", "hello-skill");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), "---\nname: hello-skill\ndescription: demo\n---\nSkill body content.");

        var config = new WaitConfig { Skills = ["my-skills"] };
        var tool = new ReadTool(config, new FakeImageCodec());
        using var args = JsonDocument.Parse("""{"path":"skill://hello-skill"}""");

        var result = await tool.ExecuteAsync(new ToolInvocation
        {
            CallId = "c1",
            Arguments = args.RootElement,
            SessionId = "s1",
            Cwd = temp.Root,
            LogsDirectory = Path.Combine(temp.Root, "logs"),
        }, CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("Skill body content.", result.Output);
    }

    [Fact]
    public void SessionAdminCheck_RecognizesLegacyV1Header_AndClosesInterruptedRuns()
    {
        using var temp = new TempDirectory("w8-arch-check-");
        var root = Path.Combine(temp.Root, "sessions");
        var cwd = Path.Combine(temp.Root, "work");
        Directory.CreateDirectory(cwd);

        // Create a v2 session with an unclosed run_batch.
        string runSessionId;
        using (var store = SessionStore.Create(root, cwd))
        {
            runSessionId = store.SessionId;
            store.AppendRunBatch(new RunAcceptedRecord("b1", "t1", [new RunAcceptedItem("r1", "scout", "scout")]));
        }

        // Write a valid legacy v1 session file alongside it.
        var sessionDir = Path.Combine(root, SessionStore.EncodeCwd(Path.GetFullPath(cwd)));
        var v1File = Path.Combine(sessionDir, "legacy-v1.jsonl");
        File.WriteAllText(v1File, """{"type":"meta","id":"legacy-v1","cwd":"C:/work","createdAt":1700000000000}""" + "\n");

        var before = SessionAdmin.Check(root, fix: false);
        Assert.DoesNotContain(before.Issues, static i => i.SessionId == "legacy-v1");
        Assert.Contains(before.Issues, i => i.SessionId == runSessionId && i.Message.Contains("interrupted subagent run", StringComparison.Ordinal));

        var fixedResult = SessionAdmin.Check(root, fix: true);
        Assert.Contains(fixedResult.Repaired, r => r.Contains("closed 1 interrupted run", StringComparison.Ordinal));

        var after = SessionAdmin.Check(root, fix: false);
        Assert.Empty(after.Issues);
    }

    private sealed class DenyingAuthorizableTool : IAuthorizableTool
    {
        public string Name => "auth_tool";
        public string Description => "test";
        public string ParametersJsonSchema => "{}";
        public string PermissionAction => ToolActions.Subagent;
        public string PermissionResource(JsonElement arguments, string cwd) => string.Empty;

        public Task<(IToolPlan? Plan, ToolResult? Denial)> AuthorizeAsync(
            string callId, JsonElement arguments, string cwd, CancellationToken ct) =>
            Task.FromResult<(IToolPlan?, ToolResult?)>((null, new ToolResult("Permission denied: subagent scout", IsError: true)));

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) =>
            throw new InvalidOperationException("Should not execute when denied.");
    }

    private sealed class RecordingToolHost(List<ToolUpdate> updates) : ISessionHostSink, IToolProgressHost
    {
        public ValueTask SendUpdateAsync(string sessionId, Wait.Cli.Protocol.AcpSessionUpdate update, CancellationToken ct) =>
            ValueTask.CompletedTask;

        public ValueTask SendToolUpdateAsync(string sessionId, ToolUpdate update, CancellationToken ct)
        {
            updates.Add(update);
            return ValueTask.CompletedTask;
        }

        public Task<PermissionChoice> RequestPermissionAsync(ToolApprovalRequest request, CancellationToken ct) =>
            Task.FromResult(PermissionChoice.AllowOnce);
    }

    private sealed class RecordingExecutionSession(string cwd, string logs) : IToolExecutionSession
    {
        public int StartCount { get; private set; }
        public string SessionId => "s1";
        public string Cwd => cwd;
        public string LogsDirectory => logs;
        public bool ForceAsk(string action) => false;
        public void RecordToolStart(SessionToolCall toolCall, string? command, string? path) => StartCount++;
        public Task RecordToolResultAsync(SessionToolCall toolCall, ToolResult result, CancellationToken ct) => Task.CompletedTask;
        public IReadOnlyList<string> GetWrittenToolResultCallIds(int entriesBefore) => [];
        public CompactRequestResult RequestCompact(CompactRequestArgs request) => new(false, "n/a");
    }

    private sealed class FakeImageCodec : IImageCodec
    {
        public (int Width, int Height) GetDimensions(byte[] source, string sourceMime) => (10, 10);
        public ResizedImage ResizeToFit(byte[] source, string sourceMime, int maxDimension, int maxBytes) =>
            new("image/jpeg", source, 10, 10);
    }
}
