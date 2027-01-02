using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SubagentSandboxTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "w8-subagent-sandbox-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly string _cwd;

    public SubagentSandboxTests()
    {
        _cwd = Path.Combine(_root, "work");
        Directory.CreateDirectory(Path.Combine(_cwd, ".wait"));
        File.WriteAllText(Path.Combine(_cwd, "file.txt"), "ok");
        File.WriteAllText(Path.Combine(_cwd, "secret.env"), "SECRET=1");
        File.WriteAllText(Path.Combine(_cwd, "denied.txt"), "no");
        File.WriteAllText(Path.Combine(_cwd, "role-denied.txt"), "no");
        File.WriteAllText(Path.Combine(_cwd, ".wait", "config.jsonc"), "{}");
        File.WriteAllText(Path.Combine(_root, "outside.txt"), "outside");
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

    private sealed class DummyTool(string name, string action) : ITool
    {
        public int Calls { get; private set; }
        public string Name => name;
        public string Description => "dummy";
        public string ParametersJsonSchema => "{}";
        public string PermissionAction => action;
        public string PermissionResource(JsonElement arguments, string cwd) => string.Empty;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ToolResult("inner-ok"));
        }
    }

    private static PermissionEngine Engine(params (string Action, string Resource, PermissionEffect Effect)[] rules)
    {
        var list = new List<PermissionRule>(PermissionEngine.BasePolicy);
        foreach (var rule in rules)
        {
            list.Add(new PermissionRule(rule.Action, rule.Resource, rule.Effect));
        }

        return new PermissionEngine(list);
    }

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task Sandbox_PermissionsTakeStricterOfParentAndRole_AskBecomesApprovalRequired()
    {
        var read = new DummyTool("read", "read");
        var guarded = new SubagentSandboxTool(read);
        var allowAll = Engine();
        var sensitive = new[] { Path.Combine(_cwd, ".wait") };

        // Base policy asks for *.env: no host prompt, tool never runs.
        var ask = await guarded.InvokeAsync(
            Args("""{"path":"secret.env"}"""), _cwd, sensitive, allowAll, allowAll, "c1", CancellationToken.None);
        Assert.True(ask.IsError);
        Assert.Contains("approval_required", ask.Output);
        Assert.Equal(0, read.Calls);

        // Parent deny wins over role allow.
        var parentDeny = Engine(("read", "*denied.txt", PermissionEffect.Deny));
        var deniedByParent = await guarded.InvokeAsync(
            Args("""{"path":"denied.txt"}"""), _cwd, sensitive, parentDeny, allowAll, "c2", CancellationToken.None);
        Assert.True(deniedByParent.IsError);
        Assert.Contains("denied: read", deniedByParent.Output);
        Assert.Equal(0, read.Calls);

        // Role deny wins over parent allow.
        var roleDeny = Engine(("read", "*role-denied.txt", PermissionEffect.Deny));
        var deniedByRole = await guarded.InvokeAsync(
            Args("""{"path":"role-denied.txt"}"""), _cwd, sensitive, allowAll, roleDeny, "c3", CancellationToken.None);
        Assert.True(deniedByRole.IsError);
        Assert.Contains("denied: read", deniedByRole.Output);
        Assert.Equal(0, read.Calls);

        // Allow executes the inner tool.
        var allowed = await guarded.InvokeAsync(
            Args("""{"path":"file.txt"}"""), _cwd, sensitive, allowAll, allowAll, "c4", CancellationToken.None);
        Assert.False(allowed.IsError);
        Assert.Equal("inner-ok", allowed.Output);
        Assert.Equal(1, read.Calls);
    }

    [Fact]
    public async Task Sandbox_RejectsOutsidePathsSensitiveDirsVirtualUrisAndUnsafePatterns()
    {
        var allow = Engine();
        var sensitive = new[] { Path.Combine(_cwd, ".wait") };
        var read = new DummyTool("read", "read");
        var guardedRead = new SubagentSandboxTool(read);

        foreach (var raw in new[]
                 {
                     """{"path":"../outside.txt"}""",
                     """{"path":"local://0.log"}""",
                     """{"path":"wait://session/current"}""",
                     """{"path":"skill://project-memory"}""",
                     """{"path":".wait/config.jsonc"}""",
                 })
        {
            var result = await guardedRead.InvokeAsync(Args(raw), _cwd, sensitive, allow, allow, "c", CancellationToken.None);
            Assert.True(result.IsError, raw);
        }

        Assert.Equal(0, read.Calls);
        var outside = await guardedRead.InvokeAsync(
            Args("""{"path":"../outside.txt"}"""), _cwd, sensitive, allow, allow, "c", CancellationToken.None);
        Assert.Contains("outside the workspace", outside.Output);

        var uri = await guardedRead.InvokeAsync(
            Args("""{"path":"wait://session/current"}"""), _cwd, sensitive, allow, allow, "c", CancellationToken.None);
        Assert.Contains("virtual URI", uri.Output);

        var proper = await guardedRead.InvokeAsync(
            Args("""{"path":".wait/config.jsonc"}"""), _cwd, sensitive, allow, allow, "c", CancellationToken.None);
        Assert.Contains("sensitive directory", proper.Output);

        Assert.Equal(PermissionEffect.Allow, allow.Evaluate("glob", "**/*.txt"));
        Assert.Equal(PermissionEffect.Allow, allow.Evaluate("read", "file.txt"));
        var globInner = new DummyTool("glob", "glob");
        var guardedGlob = new SubagentSandboxTool(globInner);
        var unsafeGlob = await guardedGlob.InvokeAsync(
            Args("""{"pattern":"../*.txt"}"""), _cwd, sensitive, allow, allow, "g1", CancellationToken.None);
        Assert.Contains("denied", unsafeGlob.Output);
        Assert.Equal(0, globInner.Calls);
        var goodGlob = await guardedGlob.InvokeAsync(
            Args("""{"pattern":"**/*.txt"}"""), _cwd, sensitive, allow, allow, "g2", CancellationToken.None);
        Assert.False(goodGlob.IsError);
        Assert.Equal(1, globInner.Calls);

        var write = new SubagentSandboxTool(new DummyTool("write", "edit"));
        var deniedTool = await write.InvokeAsync(
            Args("""{"path":"x.txt","content":"x"}"""), _cwd, sensitive, allow, allow, "w1", CancellationToken.None);
        Assert.Contains("not available to subagents", deniedTool.Output);
    }

    [Fact]
    public void Repair_MarksAcceptedRunsWithoutTerminalAsInterrupted_Once()
    {
        var sessionsRoot = Path.Combine(_root, "repair-sessions");
        var sessionId = "ses-repair-runs-1";
        using (var store = SessionStore.Create(sessionsRoot, _cwd, sessionId, model: "fake/m1"))
        {
            store.AppendUserMessage("go");
            store.AppendRunBatch(new RunAcceptedRecord(
                "b1",
                "t1",
                [new RunAcceptedItem("r1", "one", "scout"), new RunAcceptedItem("r2", "two", "scout")]));
            store.AppendRunTerminal(new RunSnapshot
            {
                RunId = "r1",
                BatchId = "b1",
                TurnId = "t1",
                Name = "one",
                Agent = "scout",
                State = RunState.Completed,
                Summary = "ok",
            });

            var appended = SessionRepair.CloseInterruptedRuns(store);
            Assert.Equal(["r2"], appended);
            var terminal = store.Entries.Last(static e => e.Type == SessionEventTypes.RunTerminal && e.RunId == "r2");
            Assert.Equal("interrupted", terminal.Status);
            Assert.Equal("process_interrupted", terminal.Reason);
            Assert.Equal("b1", terminal.BatchId);
            Assert.Equal("two", terminal.Name);
            Assert.Empty(SessionRepair.CloseInterruptedRuns(store));
        }

        var reopened = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(reopened);
        try
        {
            Assert.DoesNotContain(reopened!.LoadWarnings, static w => w.Contains("unknown session entry", StringComparison.Ordinal));
            Assert.Equal(2, reopened.Entries.Count(static e => e.Type == SessionEventTypes.RunTerminal));
        }
        finally
        {
            reopened!.Dispose();
        }
    }

    [Fact]
    public void Results_KeepIdentityStatusAndUsageWithinBatchCap_AndSpillOnce()
    {
        var longSummary = new string('a', 5000);
        var snapshots = new[]
        {
            new RunSnapshot
            {
                RunId = "r1", BatchId = "b1", TurnId = "t1", Name = "one", Agent = "scout",
                State = RunState.Completed, Summary = longSummary, InputTokens = 10, OutputTokens = 5,
            },
            new RunSnapshot
            {
                RunId = "r2", BatchId = "b1", TurnId = "t1", Name = "two", Agent = "scout",
                State = RunState.Failed, Error = "boom", InputTokens = 7, OutputTokens = 0,
            },
        };
        var spillCount = 0;
        string? spilled = null;
        Func<string, string?> writeOverflow = full =>
        {
            spillCount++;
            spilled = full;
            return "local://9.log";
        };

        var (output, allFailed) = SubagentResults.Format(snapshots, writeOverflow);
        Assert.False(allFailed);
        Assert.Equal(1, spillCount);
        Assert.NotNull(spilled);
        Assert.Contains(longSummary, spilled);
        Assert.DoesNotContain(longSummary, output);
        Assert.Contains("run r1 | one | scout | completed | in=10 out=5", output);
        Assert.Contains("run r2 | two | scout | failed | in=7 out=0 | error=boom", output);
        Assert.Contains("local://9.log", output);
        Assert.True(Encoding.UTF8.GetByteCount(output) <= SubagentResults.BatchBytes, $"output bytes={Encoding.UTF8.GetByteCount(output)}");

        var shortSnapshots = new[]
        {
            new RunSnapshot
            {
                RunId = "r3", Name = "three", Agent = "scout", State = RunState.Completed, Summary = "short",
                InputTokens = 1, OutputTokens = 2,
            },
            new RunSnapshot
            {
                RunId = "r4", Name = "four", Agent = "scout", State = RunState.Failed, Error = "bad",
            },
        };
        spillCount = 0;
        var (shortOutput, shortAllFailed) = SubagentResults.Format(shortSnapshots, writeOverflow);
        Assert.False(shortAllFailed);
        Assert.Equal(0, spillCount);
        Assert.Contains("short", shortOutput);
        Assert.Contains("error=bad", shortOutput);

        var allFailedSnapshots = new[]
        {
            new RunSnapshot { RunId = "r5", Name = "five", Agent = "scout", State = RunState.Cancelled, Reason = "timeout" },
            new RunSnapshot { RunId = "r6", Name = "six", Agent = "scout", State = RunState.Interrupted, Error = "cleanup timeout" },
        };
        var (failedOutput, allFailedResult) = SubagentResults.Format(allFailedSnapshots, writeOverflow);
        Assert.True(allFailedResult);
        Assert.Contains("run r5 | five | scout | cancelled (timeout)", failedOutput);
        Assert.Contains("run r6 | six | scout | interrupted", failedOutput);

        var many = Enumerable.Range(0, 8).Select(i => new RunSnapshot
        {
            RunId = $"m{i}",
            Name = $"n{i}",
            Agent = "scout",
            State = RunState.Completed,
            Summary = new string('z', 3000),
        }).ToArray();
        var (manyOutput, manyAllFailed) = SubagentResults.Format(many, writeOverflow);
        Assert.False(manyAllFailed);
        foreach (var item in many)
        {
            Assert.Contains($"run {item.RunId} | {item.Name} | scout | completed", manyOutput);
        }

        Assert.True(Encoding.UTF8.GetByteCount(manyOutput) <= SubagentResults.BatchBytes);
    }
}
