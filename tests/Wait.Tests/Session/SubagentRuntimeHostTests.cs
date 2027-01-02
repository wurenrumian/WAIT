using System.Text.Json;
using Wait.Cli.Dialect;
using Wait.Cli.Runtime;
using Wait.Cli.Session;
using Wait.Cli.Transport;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SubagentRuntimeHostTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "w8-subagent-host-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly string _work;
    private readonly string _sessions;

    public SubagentRuntimeHostTests()
    {
        _work = Path.Combine(_root, "work");
        _sessions = Path.Combine(_root, "sessions");
        Directory.CreateDirectory(_work);
        Directory.CreateDirectory(_sessions);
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

    [Fact]
    public async Task RuntimeHost_PublishesRunLifecycleEventsOverEventHub_AndReturnsAggregatedTaskResult()
    {
        await using var server = new FakeModelServer();
        server.BodyResponder = body => body.Contains("You are a read-only subagent", StringComparison.Ordinal)
            ? FakeModelServer.TextResponse("child evidence for " + (body.Contains("marker-a", StringComparison.Ordinal) ? "a" : "b"))
            : null;
        server.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_task",
            "task",
            JsonSerializer.Serialize(new
            {
                context = "Be brief.",
                mode = "join",
                tasks = new[]
                {
                    new { name = "one", agent = "scout", task = "look at marker-a" },
                    new { name = "two", agent = "scout", task = "look at marker-b" },
                },
            })));
        server.EnqueueSse(FakeModelServer.TextResponse("runtime host done"));

        var overlay = Path.Combine(_root, "config.jsonc");
        File.WriteAllText(overlay, $$"""
        {
          "model": "fake/test",
          "default_agent": "build",
          "agent": {
            "build": { "model": "fake/test" },
            "scout": { "mode": "subagent", "model": "fake/test", "prompt": "Be brief.", "tools": ["read", "glob", "grep"] }
          },
          "providers": {
            "fake": { "api": "openai-completions", "baseUrl": "{{server.BaseUrl}}", "auth": "none" }
          },
          "models": {
            "fake/test": {
              "provider": "fake",
              "api": "openai-completions",
              "contextWindow": 64000,
              "maxOutput": 4096
            }
          },
          "runtime": {
            "subagents": {
              "enabled": true,
              "allowedAgents": ["scout"],
              "maxConcurrent": 2,
              "maxRunsPerTurn": 4,
              "maxStepsPerRun": 4,
              "timeoutMs": 20000
            }
          },
          "permissions": [ { "action": "subagent", "resource": "scout", "effect": "allow" } ],
          "mcp": { "servers": {} }
        }
        """);

        using var trace = new TraceLogger(null);
        using var factory = new SessionWorkspaceFactory(
            new OrcaAcpDialect(),
            trace,
            new WorkspaceFactoryOptions(
                OverlayConfigPath: overlay,
                DisablePersistedApprovals: true,
                SessionRootOverride: _sessions,
                ApprovalsPath: Path.Combine(_root, "approvals.json"),
                OmpAgentDir: Path.Combine(_root, "no-omp")));
        await using var host = new WaitRuntimeHost(
            factory,
            defaultCwd: _work,
            permissionMode: RuntimePermissionMode.AllowAll);

        var snapshot = await host.OpenSessionAsync(new OpenSessionOptions(Cwd: _work));
        var events = new List<RuntimeEvent>();
        var gate = new object();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = host.Events.Subscribe(snapshot.SessionId);
        using var readCts = new CancellationTokenSource();
        var reader = Task.Run(async () =>
        {
            try
            {
                await foreach (var evt in subscription.ReadAllAsync(readCts.Token))
                {
                    lock (gate)
                    {
                        events.Add(evt);
                    }

                    if (evt.Type == "turn_completed")
                    {
                        finished.TrySetResult();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        var response = await host.PromptAsync(snapshot.SessionId, "delegate please");
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await readCts.CancelAsync();
        await reader.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("end_turn", response.StopReason);
        Assert.Equal("runtime host done", response.Text);
        Assert.True(response.ToolCalls >= 1);
        Assert.Contains(
            events,
            static e => e.Type == "tool_call_update" &&
                        e.ToolCallId == "call_task" &&
                        e.Status == "completed" &&
                        e.Text is { } text &&
                        text.Contains("| one | scout | completed", StringComparison.Ordinal) &&
                        text.Contains("| two | scout | completed", StringComparison.Ordinal));

        List<RuntimeEvent> runEvents;
        lock (gate)
        {
            runEvents = events.Where(static e => e.Type.StartsWith("run_", StringComparison.Ordinal)).ToList();
        }

        Assert.Equal(2, runEvents.Count(static e => e.Type == "run_started"));
        var terminal = runEvents.Where(static e => e.Type == "run_finished").ToList();
        Assert.Equal(2, terminal.Count);
        Assert.All(terminal, static e =>
        {
            Assert.Equal("completed", e.Status);
            Assert.Equal("scout", e.Agent);
            Assert.False(string.IsNullOrEmpty(e.RunId));
            Assert.False(string.IsNullOrEmpty(e.BatchId));
            Assert.False(string.IsNullOrEmpty(e.TurnId));
            Assert.True(e.Revision >= 2);
            Assert.True(e.InputTokens > 0);
            Assert.Equal(5, e.OutputTokens);
            Assert.StartsWith("child evidence for ", e.Text, StringComparison.Ordinal);
        });
        Assert.Equal(2, terminal.Select(static e => e.RunId).Distinct(StringComparer.Ordinal).Count());
        Assert.Single(terminal.Select(static e => e.BatchId).Distinct(StringComparer.Ordinal));
        Assert.Single(terminal.Select(static e => e.TurnId).Distinct(StringComparer.Ordinal));
    }
}
