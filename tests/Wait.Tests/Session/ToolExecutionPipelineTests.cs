using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Dialect;
using Wait.Cli.Platform;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ToolExecutionPipelineTests : IDisposable
{
    private readonly string _tempRoot;

    public ToolExecutionPipelineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "w8-tool-pipeline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort clean-up.
        }
    }

    private sealed class TestHost : ISessionHostSink
    {
        public List<AcpSessionUpdate> Updates { get; } = [];
        public List<AcpToolCallUpdate> ToolUpdates { get; } = [];
        public List<RequestPermissionParams> PermissionRequests { get; } = [];
        public PermissionOutcomeKind PermissionOutcome { get; set; } = PermissionOutcomeKind.Allow;

        public ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct)
        {
            Updates.Add(update);
            return ValueTask.CompletedTask;
        }

        public ValueTask SendToolUpdateAsync(string sessionId, AcpToolCallUpdate update, CancellationToken ct)
        {
            ToolUpdates.Add(update);
            return ValueTask.CompletedTask;
        }

        public Func<Task>? OnPermission { get; set; }

        public async Task<RequestPermissionResponse> RequestPermissionAsync(RequestPermissionParams request, CancellationToken ct)
        {
            PermissionRequests.Add(request);
            if (OnPermission is not null)
            {
                await OnPermission().ConfigureAwait(false);
            }

            var outcome = PermissionOutcome switch
            {
                PermissionOutcomeKind.Allow => new AcpPermissionOutcome("selected", "allow_once"),
                PermissionOutcomeKind.Deny => new AcpPermissionOutcome("selected", "reject_once"),
                _ => new AcpPermissionOutcome("cancelled"),
            };
            return new RequestPermissionResponse(outcome);
        }
    }

    private sealed class TestSession : IToolExecutionSession
    {
        public string SessionId => "test-session";
        public string Cwd { get; init; } = "";
        public string LogsDirectory { get; init; } = "";
        public bool AskMode { get; init; }
        public List<(string CallId, string ToolName, string Output, bool IsError)> Results { get; } = [];
        public List<string> Starts { get; } = [];
        public List<string> Pending { get; } = [];
        public List<bool> UsageUpdates { get; } = [];
        public int ActivityMarks { get; private set; }
        public IReadOnlyList<string> WrittenToolResults { get; init; } = [];

        public bool ForceAsk(string action) => AskMode;

        public void MarkActivity() => ActivityMarks++;

        public void AddPendingToolCall(string callId, string toolName) => Pending.Add(callId);

        public void RemovePendingToolCall(string callId) => Pending.Remove(callId);

        public void AppendToolExecutionStart(string callId, string toolName, long startedAt, string? command, string? path) =>
            Starts.Add(callId);

        public void AppendToolResult(string callId, string toolName, string output, bool isError, IReadOnlyList<ImagePart>? images) =>
            Results.Add((callId, toolName, output, isError));

        public int SnapshotEntryCount() => 0;

        public IReadOnlyList<string> GetWrittenToolResultCallIds(int entriesBefore) => WrittenToolResults;

        public Task SendUsageUpdateAsync(bool useEstimate, CancellationToken ct)
        {
            UsageUpdates.Add(useEstimate);
            return Task.CompletedTask;
        }

        public CompactRequestResult RequestCompact(CompactRequestArgs request) =>
            new(true, "Compaction requested.");
    }

    private sealed class FakeTool : ITool
    {
        public string Name { get; init; } = "read";
        public string Description => "fake tool";
        public string ParametersJsonSchema => "{}";
        public string PermissionAction { get; init; } = "read";
        public string PermissionResource(JsonElement arguments, string cwd) => "fake-resource";
        public Func<ToolInvocation, CancellationToken, Task<ToolResult>>? Handler { get; init; }
        public int Invocations { get; private set; }

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
        {
            Invocations++;
            return Handler is not null
                ? Handler(invocation, ct)
                : Task.FromResult(new ToolResult("ok"));
        }
    }

    private sealed class FakeMcpTool : IMcpTool
    {
        public string Name => "srv/tool";
        public string Description => "fake mcp tool";
        public string ParametersJsonSchema => "{}";
        public string PermissionAction => "mcp";
        public string PermissionResource(JsonElement arguments, string cwd) => "srv/tool";
        public string ServerName => "srv";
        public string ToolName => "tool";
        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) =>
            Task.FromResult(new ToolResult($"mcp:{invocation.Arguments.GetProperty("x").GetString()}"));
    }

    private sealed class FakeImageCodec : IImageCodec
    {
        public ResizedImage ResizeToFit(byte[] source, string sourceMime, int maxDimension, int maxBytes) =>
            new(sourceMime, source, 0, 0);

        public (int Width, int Height) GetDimensions(byte[] source, string sourceMime) => (0, 0);
    }

    private (ToolExecutionPipeline Pipeline, TestHost Host, TestSession Session, ToolRegistry Registry) Build(
        PermissionRule? denyRule = null,
        TestSession? session = null,
        TraceLogger? trace = null)
    {
        var registry = new ToolRegistry();
        var fakeTool = new FakeTool
        {
            Handler = (inv, ct) => Task.FromResult(new ToolResult("tool-output-" + inv.CallId)),
        };
        registry.Register(fakeTool);
        registry.Register(new FakeMcpTool());

        var rules = new List<PermissionRule>(PermissionEngine.BasePolicy);
        if (denyRule is not null)
        {
            rules.Add(denyRule);
        }

        var permissions = new PermissionCoordinator(new PermissionEngine(rules));
        var overflow = new OverflowStore(Path.Combine(_tempRoot, "logs"));
        var truncator = new ToolOutputTruncator(new ToolOutputConfig(), overflow);
        var images = new ImagePipeline(new ImagesConfig { NoAutoResize = true }, new FakeImageCodec());
        var host = new TestHost();
        var s = session ?? new TestSession
        {
            Cwd = _tempRoot,
            LogsDirectory = overflow.LogsDirectory,
        };
        var pipeline = new ToolExecutionPipeline(
            registry,
            permissions,
            truncator,
            images,
            host,
            s,
            trace ?? new TraceLogger(null));
        return (pipeline, host, s, registry);
    }

    [Fact]
    public async Task ExecuteAsync_AllowedTool_RunsPersistsResultAndSendsUpdates()
    {
        var (pipeline, host, session, _) = Build();

        var outcome = await pipeline.ExecuteAsync(
            new SessionToolCall { CallId = "c1", Name = "read", ArgumentsJson = """{"path":"a.txt"}""" },
            CancellationToken.None);

        Assert.Equal("tool-output-c1", outcome.Output);
        Assert.False(outcome.IsError);
        Assert.Equal(["c1"], session.Starts);
        var result = Assert.Single(session.Results);
        Assert.Equal(("c1", "read", "tool-output-c1", false), result);
        Assert.Empty(session.Pending);
        Assert.Equal([true], session.UsageUpdates);
        Assert.Equal(1, session.ActivityMarks);
        Assert.Equal(
            ["tool_call", "tool_call_update", "tool_call_update"],
            host.ToolUpdates.Select(u => u.SessionUpdate).ToArray());
        Assert.Equal("pending", host.ToolUpdates[0].Status);
        Assert.Equal("in_progress", host.ToolUpdates[1].Status);
        Assert.Equal("completed", host.ToolUpdates[2].Status);
        Assert.Equal("c1", host.ToolUpdates[2].ToolCallId);
    }

    [Fact]
    public async Task ExecuteAsync_UnknownTool_RecordsErrorAndFailedUpdate()
    {
        var (pipeline, host, session, _) = Build();

        var outcome = await pipeline.ExecuteAsync(
            new SessionToolCall { CallId = "c2", Name = "missing", ArgumentsJson = "{}" },
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Equal("Unknown tool: missing", outcome.Output);
        var result = Assert.Single(session.Results);
        Assert.True(result.IsError);
        Assert.Equal("Unknown tool: missing", result.Output);
        Assert.Equal(["tool_call", "tool_call_update"], host.ToolUpdates.Select(u => u.SessionUpdate).ToArray());
        Assert.Equal("failed", host.ToolUpdates[1].Status);
    }

    [Fact]
    public async Task ExecuteAsync_DeniedPermission_DoesNotInvokeToolAndRecordsDeniedResult()
    {
        var (pipeline, host, session, _) = Build(
            new PermissionRule("read", "**", PermissionEffect.Deny));

        var outcome = await pipeline.ExecuteAsync(
            new SessionToolCall { CallId = "c3", Name = "read", ArgumentsJson = """{"path":"x"}""" },
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Equal("Permission denied: read fake-resource", outcome.Output);
        Assert.Empty(session.Starts);
        var result = Assert.Single(session.Results);
        Assert.True(result.IsError);
        Assert.Empty(host.PermissionRequests);
    }

    [Fact]
    public async Task ExecuteAsync_HostCancelsPermission_RecordsCancelledResultAndThrowsPermissionCancelled()
    {
        var overflow = new OverflowStore(Path.Combine(_tempRoot, "logs"));
        var registry = new ToolRegistry();
        registry.Register(new FakeTool());
        var hostCancelled = new TestHost { PermissionOutcome = PermissionOutcomeKind.Cancelled };
        var cancelledSession = new TestSession { Cwd = _tempRoot, LogsDirectory = overflow.LogsDirectory };
        var cancelledPipeline = new ToolExecutionPipeline(
            registry,
            new PermissionCoordinator(new PermissionEngine([new PermissionRule("read", "**", PermissionEffect.Ask)])),
            new ToolOutputTruncator(new ToolOutputConfig(), overflow),
            new ImagePipeline(new ImagesConfig { NoAutoResize = true }, new FakeImageCodec()),
            hostCancelled,
            cancelledSession,
            new TraceLogger(null));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledPipeline.ExecuteAsync(
            new SessionToolCall { CallId = "c4", Name = "read", ArgumentsJson = """{"path":"x"}""" },
            CancellationToken.None));

        var result = Assert.Single(cancelledSession.Results);
        Assert.True(result.IsError);
        Assert.Equal("[Permission request cancelled]", result.Output);
        Assert.Single(hostCancelled.PermissionRequests);
        Assert.Equal("test-session", hostCancelled.PermissionRequests[0].SessionId);
    }

    [Fact]
    public async Task ExecuteAsync_ToolThrows_RecordsFailureOutcome()
    {
        var registry = new ToolRegistry();
        registry.Register(new FakeTool
        {
            Handler = (_, _) => throw new InvalidOperationException("boom"),
        });
        var overflow = new OverflowStore(Path.Combine(_tempRoot, "logs"));
        var host = new TestHost();
        var session = new TestSession { Cwd = _tempRoot, LogsDirectory = overflow.LogsDirectory };
        var pipeline = new ToolExecutionPipeline(
            registry,
            new PermissionCoordinator(new PermissionEngine(PermissionEngine.BasePolicy)),
            new ToolOutputTruncator(new ToolOutputConfig(), overflow),
            new ImagePipeline(new ImagesConfig { NoAutoResize = true }, new FakeImageCodec()),
            host,
            session,
            new TraceLogger(null));

        var outcome = await pipeline.ExecuteAsync(
            new SessionToolCall { CallId = "c5", Name = "read", ArgumentsJson = "{}" },
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("Tool 'read' failed: boom", outcome.Output, StringComparison.Ordinal);
        Assert.True(Assert.Single(session.Results).IsError);
        Assert.Equal("failed", host.ToolUpdates[^1].Status);
    }

    [Fact]
    public async Task ExecuteAsync_FileChangedWhileApprovalPending_ReturnsFileChangedAndKeepsExternalContent()
    {
        var registry = new ToolRegistry();
        registry.Register(new Wait.Cli.Tools.Builtin.EditTool(new Wait.Cli.Platform.Windows.Win32AtomicFileStore()));
        var overflow = new OverflowStore(Path.Combine(_tempRoot, "logs"));
        var host = new TestHost();
        var path = Path.Combine(_tempRoot, "planned.txt");
        await File.WriteAllTextAsync(path, "old");
        host.OnPermission = async () => await File.WriteAllTextAsync(path, "new");

        var session = new TestSession { Cwd = _tempRoot, LogsDirectory = overflow.LogsDirectory };
        var pipeline = new ToolExecutionPipeline(
            registry,
            new PermissionCoordinator(new PermissionEngine([new PermissionRule("edit", "**", PermissionEffect.Ask)])),
            new ToolOutputTruncator(new ToolOutputConfig(), overflow),
            new ImagePipeline(new ImagesConfig { NoAutoResize = true }, new FakeImageCodec()),
            host,
            session,
            new TraceLogger(null));

        var outcome = await pipeline.ExecuteAsync(
            new SessionToolCall
            {
                CallId = "c-plan-1",
                Name = "edit",
                ArgumentsJson = """{"path":"planned.txt","oldString":"old","newString":"changed"}""",
            },
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("file_changed", outcome.Output);
        Assert.Equal("new", await File.ReadAllTextAsync(path));
        var perm = Assert.Single(host.PermissionRequests);
        var diff = Assert.Single(perm.ToolCall.Content!, item => item.Type == "diff");
        Assert.Equal("old", diff.OldText);
        Assert.Equal("changed", diff.NewText);
    }

    [Fact]
    public async Task ExecuteAsync_PlannedEditCancelledAtApproval_DoesNotWrite()
    {
        var registry = new ToolRegistry();
        registry.Register(new Wait.Cli.Tools.Builtin.EditTool(new Wait.Cli.Platform.Windows.Win32AtomicFileStore()));
        var overflow = new OverflowStore(Path.Combine(_tempRoot, "logs"));
        var host = new TestHost { PermissionOutcome = PermissionOutcomeKind.Cancelled };
        var path = Path.Combine(_tempRoot, "cancelled-plan.txt");
        await File.WriteAllTextAsync(path, "old");

        var session = new TestSession { Cwd = _tempRoot, LogsDirectory = overflow.LogsDirectory };
        var pipeline = new ToolExecutionPipeline(
            registry,
            new PermissionCoordinator(new PermissionEngine([new PermissionRule("edit", "**", PermissionEffect.Ask)])),
            new ToolOutputTruncator(new ToolOutputConfig(), overflow),
            new ImagePipeline(new ImagesConfig { NoAutoResize = true }, new FakeImageCodec()),
            host,
            session,
            new TraceLogger(null));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ExecuteAsync(
            new SessionToolCall
            {
                CallId = "c-plan-2",
                Name = "edit",
                ArgumentsJson = """{"path":"cancelled-plan.txt","oldString":"old","newString":"changed"}""",
            },
            CancellationToken.None));

        Assert.Equal("old", await File.ReadAllTextAsync(path));
        Assert.Equal("[Permission request cancelled]", Assert.Single(session.Results).Output);
    }

    [Fact]
    public async Task SynthesizeCancelledResults_OnlyWritesMissingToolResults()
    {
        var (pipeline, host, session, _) = Build(session: new TestSession
        {
            Cwd = _tempRoot,
            LogsDirectory = Path.Combine(_tempRoot, "logs"),
            WrittenToolResults = ["c1"],
        });

        await pipeline.SynthesizeCancelledResultsAsync(
            [
                new SessionToolCall { CallId = "c1", Name = "read", ArgumentsJson = "{}" },
                new SessionToolCall { CallId = "c2", Name = "read", ArgumentsJson = "{}" },
            ],
            entriesBefore: 3);

        var result = Assert.Single(session.Results);
        Assert.Equal("c2", result.CallId);
        Assert.True(result.IsError);
        Assert.Equal("[Tool execution cancelled]", result.Output);
        Assert.Equal("failed", host.ToolUpdates[^1].Status);
        Assert.Equal("c2", host.ToolUpdates[^1].ToolCallId);
    }

    [Fact]
    public async Task ExecuteSubToolAsync_NonMcpTool_ReturnsUnknownMcpErrorWithoutEvents()
    {
        var (pipeline, host, _, _) = Build();

        var outcome = await pipeline.ExecuteSubToolAsync(
            "read",
            JsonDocument.Parse("{}").RootElement.Clone(),
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Equal("Unknown MCP tool: read", outcome.Output);
        Assert.Empty(host.ToolUpdates);
    }

    [Fact]
    public async Task ExecuteSubToolAsync_McpTool_RunsAndDoesNotPersistToolResult()
    {
        var (pipeline, host, session, _) = Build();

        var outcome = await pipeline.ExecuteSubToolAsync(
            "srv/tool",
            JsonDocument.Parse("""{"x":"v"}""").RootElement.Clone(),
            CancellationToken.None);

        Assert.Equal("mcp:v", outcome.Output);
        Assert.False(outcome.IsError);
        Assert.Empty(session.Results);
        Assert.Equal(["tool_call", "tool_call_update", "tool_call_update"], host.ToolUpdates.Select(u => u.SessionUpdate).ToArray());
        Assert.StartsWith("call_", host.ToolUpdates[0].ToolCallId, StringComparison.Ordinal);
        Assert.Equal("completed", host.ToolUpdates[^1].Status);
    }

    [Fact]
    public async Task ExecuteAsync_DeferredMcpTool_RejectedTopLevelButCallableAsSubTool()
    {
        var registry = new ToolRegistry();
        registry.Register(new FakeTool());
        registry.RegisterDeferred(new FakeMcpTool());
        var overflow = new OverflowStore(Path.Combine(_tempRoot, "logs"));
        var host = new TestHost();
        var session = new TestSession { Cwd = _tempRoot, LogsDirectory = overflow.LogsDirectory };
        var pipeline = new ToolExecutionPipeline(
            registry,
            new PermissionCoordinator(new PermissionEngine(PermissionEngine.BasePolicy)),
            new ToolOutputTruncator(new ToolOutputConfig(), overflow),
            new ImagePipeline(new ImagesConfig { NoAutoResize = true }, new FakeImageCodec()),
            host,
            session,
            new TraceLogger(null));

        var direct = await pipeline.ExecuteAsync(
            new SessionToolCall { CallId = "d1", Name = "srv/tool", ArgumentsJson = """{"x":"1"}""" },
            CancellationToken.None);

        Assert.True(direct.IsError);
        Assert.Equal("Unknown tool: srv/tool", direct.Output);

        var sub = await pipeline.ExecuteSubToolAsync(
            "srv/tool",
            JsonDocument.Parse("""{"x":"2"}""").RootElement.Clone(),
            CancellationToken.None);

        Assert.False(sub.IsError, sub.Output);
        Assert.Equal("mcp:2", sub.Output);
    }
}
