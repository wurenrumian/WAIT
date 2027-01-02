using Wait.Cli.Cli;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Session;

public sealed class InterruptedTurnRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "w8-repair-tests-" + Guid.NewGuid().ToString("N")[..12]);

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

    private string SessionsRoot => Path.Combine(_root, "sessions");

    private string Cwd(string name)
    {
        var dir = Path.Combine(_root, "work", name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Iso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static void WriteRawLock(string root, string sessionId, int pid, DateTimeOffset startedAt)
    {
        var path = SessionLock.GetLockPath(root, sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(
            path,
            $$"""{"pid":{{pid}},"startedAt":"{{Iso(startedAt)}}","host":"{{Environment.MachineName}}","sessionId":"{{sessionId}}"}""");
    }

    [Fact]
    public void Repair_AssistantToolCallWithoutResult_AppendsSyntheticToolResultAndAbortedAssistant()
    {
        var cwd = Cwd("tool-missing");
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-tool-missing", model: "fake/model"))
        {
            store.AppendUserMessage("run echo");
            store.AppendAssistantMessage(
                null,
                toolCalls: [new SessionToolCall { CallId = "c1", Name = "shell", ArgumentsJson = "{\"command\":\"echo hi\"}" }],
                stopReason: "toolUse");
            store.AppendToolExecutionStart("c1", "shell", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), command: "echo hi");
            store.AppendSessionExit("eof", "normal", ["c1"]);
        }

        using (var store = SessionStore.Open(SessionsRoot, "s-tool-missing"))
        {
            Assert.NotNull(store);
            var plan = SessionRepair.Analyze(store!);
            Assert.True(plan.NeedsRepair);
            var missing = Assert.Single(plan.MissingToolResults);
            Assert.Equal("c1", missing.ToolCallId);
            Assert.Equal("shell", missing.ToolName);
            Assert.Contains(plan.Issues, i => i.Kind == "missing_tool_result");
            Assert.Contains(plan.Issues, i => i.Message.Contains("c1", StringComparison.Ordinal));

            var beforeCount = store!.Entries.Count;
            var result = SessionRepair.RepairIfNeeded(store);
            Assert.True(result.NeededRepair);
            Assert.True(result.Repaired);
            Assert.Equal(2, result.AddedEntryIds.Count);
            Assert.Equal(beforeCount + 2, store.Entries.Count);

            var added = store.Entries.TakeLast(2).ToArray();
            Assert.Equal(SessionEventTypes.Message, added[0].Type);
            Assert.Equal("toolResult", added[0].Role);
            Assert.Equal("c1", added[0].ToolCallId);
            Assert.Equal("shell", added[0].ToolName);
            Assert.True(added[0].IsError);
            Assert.Equal(SessionRepair.InterruptedToolOutput, Assert.Single(added[0].Content!).Text);
            Assert.Equal(added[0].Id, added[1].ParentId);

            Assert.Equal("assistant", added[1].Role);
            Assert.Equal("aborted", added[1].StopReason);
            Assert.Equal(SessionRepair.AbortedAssistantText, Assert.Single(added[1].Content!).Text);

            var raw = store.BuildRawMessages();
            Assert.Equal(4, raw.Count);
            ReductionReplayer.ValidateInvariants(raw);
            Assert.Equal(ChatRole.Tool, raw[2].Role);
            var toolResult = Assert.IsType<ToolResultPart>(Assert.Single(raw[2].Parts));
            Assert.Equal("c1", toolResult.CallId);
            Assert.True(toolResult.IsError);
            Assert.Equal(SessionRepair.InterruptedToolOutput, toolResult.Content);
            Assert.Equal(ChatRole.Assistant, raw[3].Role);
        }

        // Second open/repair is idempotent: no new entries, file unchanged.
        var filePath = SessionStore.FindSessionFile(SessionsRoot, "s-tool-missing")!;
        var bytesBefore = File.ReadAllBytes(filePath);
        long lineCountBefore;
        using (var store = SessionStore.Open(SessionsRoot, "s-tool-missing"))
        {
            Assert.NotNull(store);
            var plan = SessionRepair.Analyze(store!);
            Assert.False(plan.NeedsRepair);
            Assert.Empty(plan.Issues);
            var result = SessionRepair.RepairIfNeeded(store!);
            Assert.False(result.NeededRepair);
            Assert.False(result.Repaired);
            Assert.Empty(result.AddedEntryIds);
            lineCountBefore = File.ReadAllLines(store!.FilePath).Length;
        }

        var bytesAfter = File.ReadAllBytes(filePath);
        Assert.Equal(bytesBefore, bytesAfter);
        Assert.Equal(7, lineCountBefore); // header + user + assistant + start + exit + synthetic result + synthetic assistant
    }

    [Fact]
    public void Repair_UnansweredUser_AppendsAbortedAssistantOnly()
    {
        var cwd = Cwd("user-only");
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-user-only"))
        {
            store.AppendUserMessage("hello?");
        }

        using var opened = SessionStore.Open(SessionsRoot, "s-user-only");
        Assert.NotNull(opened);
        var result = SessionRepair.RepairIfNeeded(opened!);
        Assert.True(result.Repaired);
        Assert.Single(result.AddedEntryIds);
        var added = opened!.Entries[^1];
        Assert.Equal("assistant", added.Role);
        Assert.Equal("aborted", added.StopReason);
        Assert.Equal(SessionRepair.AbortedAssistantText, Assert.Single(added.Content!).Text);

        var raw = opened.BuildRawMessages();
        Assert.Equal(2, raw.Count);
        ReductionReplayer.ValidateInvariants(raw);
        Assert.Equal(ChatRole.Assistant, raw[1].Role);

        var second = SessionRepair.RepairIfNeeded(opened);
        Assert.False(second.Repaired);
    }

    [Fact]
    public void Repair_PartialToolResults_CompletesOnlyMissingCalls_AndTerminatesTurn()
    {
        var cwd = Cwd("partial");
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-partial"))
        {
            store.AppendUserMessage("two calls");
            store.AppendAssistantMessage(
                null,
                toolCalls:
                [
                    new SessionToolCall { CallId = "c1", Name = "read", ArgumentsJson = "{}" },
                    new SessionToolCall { CallId = "c2", Name = "glob", ArgumentsJson = "{}" },
                ],
                stopReason: "toolUse");
            store.AppendToolResult("c1", "read", "file content", isError: false);
        }

        using var opened = SessionStore.Open(SessionsRoot, "s-partial");
        Assert.NotNull(opened);
        var plan = SessionRepair.Analyze(opened!);
        var missing = Assert.Single(plan.MissingToolResults);
        Assert.Equal("c2", missing.ToolCallId);
        Assert.Equal("glob", missing.ToolName);

        var result = SessionRepair.RepairIfNeeded(opened);
        Assert.True(result.Repaired);
        Assert.Equal(2, result.AddedEntryIds.Count);
        var raw = opened!.BuildRawMessages();
        Assert.Equal(5, raw.Count);
        ReductionReplayer.ValidateInvariants(raw);
        Assert.Equal("file content", Assert.IsType<ToolResultPart>(Assert.Single(raw[2].Parts)).Content);
        Assert.Equal("c2", Assert.IsType<ToolResultPart>(Assert.Single(raw[3].Parts)).CallId);
        Assert.Equal(ChatRole.Assistant, raw[4].Role);
    }

    [Fact]
    public void Repair_UnansweredToolResult_AppendsAbortedAssistantOnly()
    {
        var cwd = Cwd("tool-result-tail");
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-result-tail"))
        {
            store.AppendUserMessage("call");
            store.AppendAssistantMessage(
                null,
                toolCalls: [new SessionToolCall { CallId = "c1", Name = "read", ArgumentsJson = "{}" }],
                stopReason: "toolUse");
            store.AppendToolResult("c1", "read", "ok", isError: false);
        }

        using var opened = SessionStore.Open(SessionsRoot, "s-result-tail");
        Assert.NotNull(opened);
        var plan = SessionRepair.Analyze(opened!);
        Assert.True(plan.NeedsRepair);
        Assert.Empty(plan.MissingToolResults);
        Assert.True(plan.NeedsSyntheticAssistant);
        var result = SessionRepair.RepairIfNeeded(opened);
        Assert.True(result.Repaired);
        Assert.Single(result.AddedEntryIds);
        var raw = opened!.BuildRawMessages();
        Assert.Equal(4, raw.Count);
        ReductionReplayer.ValidateInvariants(raw);
        Assert.Equal("aborted", opened.Entries[^1].StopReason);
    }

    [Fact]
    public void Repair_CompleteSessions_IsNoOp()
    {
        var cwd = Cwd("complete");
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-complete"))
        {
            store.AppendUserMessage("hi");
            store.AppendAssistantMessage("hello");
        }

        var path = SessionStore.FindSessionFile(SessionsRoot, "s-complete")!;
        var before = File.ReadAllBytes(path);
        using (var opened = SessionStore.Open(SessionsRoot, "s-complete"))
        {
            Assert.NotNull(opened);
            Assert.False(SessionRepair.Analyze(opened!).NeedsRepair);
            Assert.Empty(SessionRepair.FindIssues(opened!));
            var result = SessionRepair.RepairIfNeeded(opened!);
            Assert.False(result.Repaired);
        }

        Assert.Equal(before, File.ReadAllBytes(path));

        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-complete-tool"))
        {
            store.AppendUserMessage("run");
            store.AppendAssistantMessage(
                null,
                toolCalls: [new SessionToolCall { CallId = "c1", Name = "read", ArgumentsJson = "{}" }],
                stopReason: "toolUse");
            store.AppendToolResult("c1", "read", "ok");
            store.AppendAssistantMessage("done");
        }

        using var opened2 = SessionStore.Open(SessionsRoot, "s-complete-tool");
        Assert.NotNull(opened2);
        Assert.False(SessionRepair.Analyze(opened2!).NeedsRepair);
        Assert.False(SessionRepair.RepairIfNeeded(opened2!).Repaired);
    }

    [Fact]
    public void Repair_MultipleMissingToolCalls_PairInOrderAndValidate()
    {
        var cwd = Cwd("multi-missing");
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-multi"))
        {
            store.AppendUserMessage("run two");
            store.AppendAssistantMessage(
                null,
                toolCalls:
                [
                    new SessionToolCall { CallId = "c1", Name = "shell", ArgumentsJson = "{}" },
                    new SessionToolCall { CallId = "c2", Name = "read", ArgumentsJson = "{}" },
                ],
                stopReason: "toolUse");
            store.AppendSessionExit("process_exit", "process_exit");
        }

        using var opened = SessionStore.Open(SessionsRoot, "s-multi");
        Assert.NotNull(opened);
        var result = SessionRepair.RepairIfNeeded(opened!);
        Assert.True(result.Repaired);
        Assert.Equal(3, result.AddedEntryIds.Count);
        var raw = opened!.BuildRawMessages();
        Assert.Equal(5, raw.Count);
        ReductionReplayer.ValidateInvariants(raw);
        Assert.Equal("c1", Assert.IsType<ToolResultPart>(Assert.Single(raw[2].Parts)).CallId);
        Assert.Equal("c2", Assert.IsType<ToolResultPart>(Assert.Single(raw[3].Parts)).CallId);
        Assert.Equal(ChatRole.Assistant, raw[4].Role);
    }

    [Fact]
    public void AdminCheck_ReportsUnfinishedTurn_AndFixRepairsAndCleansStaleLocks()
    {
        var cwd = Cwd("check-repair");
        using (var healthy = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-healthy"))
        {
            healthy.AppendUserMessage("hi");
            healthy.AppendAssistantMessage("done");
        }

        using (var broken = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-broken"))
        {
            broken.AppendUserMessage("run");
            broken.AppendAssistantMessage(
                null,
                toolCalls: [new SessionToolCall { CallId = "c1", Name = "shell", ArgumentsJson = "{\"command\":\"echo hi\"}" }],
                stopReason: "toolUse");
            broken.AppendToolExecutionStart("c1", "shell", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), command: "echo hi");
        }

        var now = DateTimeOffset.UtcNow;
        WriteRawLock(SessionsRoot, "s-broken", int.MaxValue, now);
        Assert.True(SessionLock.TryAcquire("s-healthy", SessionsRoot, out var healthyLock));

        try
        {
            var before = SessionAdmin.Check(SessionsRoot);
            Assert.False(before.Ok);
            Assert.Empty(before.Fixed);
            Assert.Empty(before.Repaired);
            Assert.Contains(before.Issues, i => i.SessionId == "s-broken" && i.Message.Contains("missing tool_result", StringComparison.Ordinal));
            Assert.Contains(before.Issues, i => i.SessionId == "s-broken" && i.Message.Contains("stale lock", StringComparison.Ordinal));
            Assert.DoesNotContain(before.Issues, i => i.SessionId == "s-healthy");
            Assert.True(File.Exists(SessionLock.GetLockPath(SessionsRoot, "s-broken")));
            Assert.True(File.Exists(SessionLock.GetLockPath(SessionsRoot, "s-healthy")));

            var fixedResult = SessionAdmin.Check(SessionsRoot, fix: true, now: now);
            Assert.False(fixedResult.Ok);
            Assert.Empty(fixedResult.Fixed);
            Assert.Contains(fixedResult.Repaired, r => r.Contains("removed stale lock: s-broken", StringComparison.Ordinal));
            Assert.Contains(fixedResult.Repaired, r => r.Contains("synthetic tool_result", StringComparison.Ordinal));
            Assert.Contains(fixedResult.Issues, i => i.SessionId == "s-broken" && i.Message.StartsWith("repaired:", StringComparison.Ordinal));
            Assert.False(File.Exists(SessionLock.GetLockPath(SessionsRoot, "s-broken")));
            Assert.True(File.Exists(SessionLock.GetLockPath(SessionsRoot, "s-healthy")));
            Assert.True(SessionLock.IsLocked(SessionsRoot, "s-healthy"));

            using (var repairedStore = SessionStore.Open(SessionsRoot, "s-broken"))
            {
                Assert.NotNull(repairedStore);
                var raw = repairedStore!.BuildRawMessages();
                ReductionReplayer.ValidateInvariants(raw);
                Assert.Equal(4, raw.Count);
            }

            var after = SessionAdmin.Check(SessionsRoot);
            Assert.True(after.Ok);
            Assert.Empty(after.Issues);
            Assert.Empty(after.Repaired);

            // Idempotent: a second --fix does not append again.
            var path = SessionStore.FindSessionFile(SessionsRoot, "s-broken")!;
            var bytes = File.ReadAllBytes(path);
            var secondFix = SessionAdmin.Check(SessionsRoot, fix: true, now: now);
            Assert.True(secondFix.Ok);
            Assert.Empty(secondFix.Repaired);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally
        {
            healthyLock!.Release();
        }
    }

    [Fact]
    public void DanglingToolExecutionStart_CheckFix_ConvergesToOkTrue()
    {
        var cwd = Cwd("dangling-start");
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-dangling", model: "fake/model"))
        {
            store.AppendUserMessage("hello");
            store.AppendAssistantMessage("done");
            store.AppendToolExecutionStart("call_orphan", "shell", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), command: "echo orphan");
        }

        var before = SessionAdmin.Check(SessionsRoot);
        Assert.False(before.Ok);
        Assert.Contains(before.Issues, i =>
            i.SessionId == "s-dangling" && i.Message.Contains("has no tool_result", StringComparison.Ordinal));

        var fixedResult = SessionAdmin.Check(SessionsRoot, fix: true);
        Assert.Contains(fixedResult.Repaired, r => r.Contains("call_orphan", StringComparison.Ordinal));

        var after = SessionAdmin.Check(SessionsRoot);
        Assert.True(after.Ok, string.Join("; ", after.Issues.Select(static i => i.Message)));
        Assert.Empty(after.Issues);

        using var reopened = SessionStore.Open(SessionsRoot, "s-dangling");
        Assert.NotNull(reopened);
        ReductionReplayer.ValidateInvariants(reopened!.BuildRawMessages());

        var path = SessionStore.FindSessionFile(SessionsRoot, "s-dangling")!;
        var bytes = File.ReadAllBytes(path);
        var secondFix = SessionAdmin.Check(SessionsRoot, fix: true);
        Assert.True(secondFix.Ok);
        Assert.Empty(secondFix.Repaired);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void Analyze_DetectsMissingToolResultInMiddleOfActiveHistory()
    {
        var cwd = Cwd("middle-missing");
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-middle", model: "fake/model"))
        {
            store.AppendUserMessage("run");
            store.AppendAssistantMessage(
                null,
                toolCalls: [new SessionToolCall { CallId = "c_mid", Name = "shell", ArgumentsJson = "{}" }],
                stopReason: "toolUse");
            store.AppendAssistantMessage("next message without result");
        }

        using var opened = SessionStore.Open(SessionsRoot, "s-middle");
        Assert.NotNull(opened);
        var plan = SessionRepair.Analyze(opened!);
        Assert.Contains(plan.Issues, i =>
            i.Kind == "missing_tool_result" && i.ToolCallId == "c_mid");
    }

    [Fact]
    public void SessionCliCheck_ReportsUnfinishedTurn_AndFixRepairs()
    {
        var cwd = Cwd("cli-check");
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-cli-broken"))
        {
            store.AppendUserMessage("unfinished");
        }

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = SessionCommand.Run(["check", "--root", SessionsRoot], stdout, stderr);
        Assert.Equal(1, exit);
        Assert.Contains("unfinished turn", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("s-cli-broken", stdout.ToString(), StringComparison.Ordinal);

        stdout = new StringWriter();
        stderr = new StringWriter();
        exit = SessionCommand.Run(["check", "--fix", "--root", SessionsRoot], stdout, stderr);
        Assert.Equal(1, exit);
        Assert.Contains("repaired: synthetic assistant message", stdout.ToString(), StringComparison.Ordinal);

        stdout = new StringWriter();
        stderr = new StringWriter();
        exit = SessionCommand.Run(["check", "--root", SessionsRoot], stdout, stderr);
        Assert.Equal(0, exit);
        Assert.Contains("OK", stdout.ToString(), StringComparison.Ordinal);

        using var storeAfter = SessionStore.Open(SessionsRoot, "s-cli-broken");
        Assert.NotNull(storeAfter);
        Assert.Equal("aborted", storeAfter!.Entries[^1].StopReason);
    }

    [Fact]
    public void AdminPrune_CleansStaleLocks_ButKeepsActiveLocks()
    {
        var cwd = Cwd("prune-locks");
        var now = DateTimeOffset.UtcNow;
        using (var stale = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-stale"))
        {
            stale.AppendUserMessage("hi");
            stale.AppendAssistantMessage("ok");
        }

        using (var active = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-active"))
        {
            active.AppendUserMessage("hi");
            active.AppendAssistantMessage("ok");
        }

        WriteRawLock(SessionsRoot, "s-stale", int.MaxValue, now);
        Assert.True(SessionLock.TryAcquire("s-active", SessionsRoot, out var activeLock));
        try
        {
            var result = SessionAdmin.Prune(new SessionPruneOptions(
                SessionsRoot,
                DryRun: false,
                Yes: true,
                RetentionDays: 30,
                TrashRetentionDays: 7,
                Now: now));

            Assert.Equal(0, result.ExitCode);
            Assert.Null(result.Error);
            Assert.Empty(result.Actions);
            Assert.False(File.Exists(SessionLock.GetLockPath(SessionsRoot, "s-stale")));
            Assert.True(File.Exists(SessionLock.GetLockPath(SessionsRoot, "s-active")));
            Assert.True(SessionLock.IsLocked(SessionsRoot, "s-active"));
        }
        finally
        {
            activeLock!.Release();
        }
    }
}
