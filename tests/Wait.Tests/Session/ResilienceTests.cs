using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Transport;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ResilienceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "w8-resilience-tests-" + Guid.NewGuid().ToString("N")[..12]);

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

    private static List<JsonElement> ReadLines(string path)
    {
        var result = new List<JsonElement>();
        foreach (var line in SessionTestFile.ReadAllLines(path))
        {
            if (line.Length == 0)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(line);
            result.Add(doc.RootElement.Clone());
        }

        return result;
    }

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

    [Fact]
    public async Task OverflowStore_ConcurrentSessionsSameCwd_NeverCollide()
    {
        var logs = Path.Combine(_root, "shared-logs");
        var stores = Enumerable.Range(0, 4).Select(_ => new OverflowStore(logs)).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = stores.Select((store, index) => Task.Run(async () =>
        {
            await start.Task.ConfigureAwait(false);
            for (var i = 0; i < 50; i++)
            {
                var uri = store.Write($"store-{index}-write-{i}");
                Assert.Matches(@"^local://\d+\.log$", uri);
            }
        })).ToArray();

        start.SetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(200, Directory.GetFiles(logs, "*.log").Length);
        Assert.Empty(Directory.GetFiles(logs, "*.tmp"));

        var reader = new OverflowStore(logs);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 200; i++)
        {
            Assert.True(reader.TryRead(OverflowStore.LocalUriFor(i), out var content), $"missing local://{i}.log");
            Assert.Matches(@"^store-\d+-write-\d+$", content);
            Assert.True(seen.Add(content), $"duplicate content {content}");
        }
    }

    [Fact]
    public void SessionStore_NewEntryTypes_SerializeInV2Shape_AndAreIgnoredByModelHistory()
    {
        var cwd = Cwd("entries");
        var startedAt = DateTimeOffset.Parse("2026-12-31T10:00:00.000Z", CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
        var recordedAt = startedAt + 5000;
        string path;
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-entries", model: "fake/model"))
        {
            path = store.FilePath;
            store.AppendUserMessage("hello");
            store.AppendAssistantMessage("hi", stopReason: "stop");
            var startId = store.AppendToolExecutionStart("call_1", "shell", startedAt, command: "echo hi");
            var pathStartId = store.AppendToolExecutionStart("call_2", "read", startedAt, path: "a/b.txt");
            var bareStartId = store.AppendToolExecutionStart("call_3", "glob", startedAt);
            var exitId = store.AppendSessionExit("eof", "normal", ["call_x"], recordedAt);
            Assert.NotEqual(startId, pathStartId);
            Assert.NotEqual(pathStartId, bareStartId);
            Assert.NotEqual(bareStartId, exitId);
            store.Flush();
            store.Flush();
        }

        var docs = ReadLines(path);
        Assert.Equal(7, docs.Count); // header + user + assistant + 3 starts + exit

        var start = docs[3];
        var startProps = start.EnumerateObject().Select(static p => p.Name).ToArray();
        Assert.Equal("type,id,parentId,timestamp,toolCallId,toolName,startedAt,args", string.Join(',', startProps));
        Assert.Equal("tool_execution_start", start.GetProperty("type").GetString());
        Assert.Equal(docs[2].GetProperty("id").GetString(), start.GetProperty("parentId").GetString());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", start.GetProperty("timestamp").GetString());
        Assert.Equal("call_1", start.GetProperty("toolCallId").GetString());
        Assert.Equal("shell", start.GetProperty("toolName").GetString());
        Assert.Equal("2026-12-31T10:00:00.000Z", start.GetProperty("startedAt").GetString());
        Assert.Equal("echo hi", start.GetProperty("args").GetProperty("command").GetString());
        Assert.False(start.GetProperty("args").TryGetProperty("path", out _));

        var pathStart = docs[4];
        Assert.True(pathStart.GetProperty("args").TryGetProperty("path", out var pathProp));
        Assert.Equal("a/b.txt", pathProp.GetString());
        Assert.False(pathStart.GetProperty("args").TryGetProperty("command", out _));

        var bareStart = docs[5];
        Assert.False(bareStart.TryGetProperty("args", out _));

        var exit = docs[6];
        var exitProps = exit.EnumerateObject().Select(static p => p.Name).ToArray();
        Assert.Equal("type,id,parentId,timestamp,reason,kind,recordedAt,pendingToolCalls", string.Join(',', exitProps));
        Assert.Equal("session_exit", exit.GetProperty("type").GetString());
        Assert.Equal("eof", exit.GetProperty("reason").GetString());
        Assert.Equal("normal", exit.GetProperty("kind").GetString());
        Assert.Equal("2026-12-31T10:00:05.000Z", exit.GetProperty("recordedAt").GetString());
        Assert.Equal("call_x", exit.GetProperty("pendingToolCalls")[0].GetString());

        using var reopened = SessionStore.Open(SessionsRoot, "s-entries");
        Assert.NotNull(reopened);
        Assert.Empty(reopened!.LoadWarnings);
        Assert.Equal(6, reopened.Entries.Count);
        Assert.Equal(3, reopened.Entries.Count(e => e.Type == SessionEventTypes.ToolExecutionStart));
        Assert.Single(reopened.Entries, e => e.Type == SessionEventTypes.SessionExit);
        var raw = reopened.BuildRawMessages();
        Assert.Equal(2, raw.Count); // tool_execution_start / session_exit never enter model history
        Assert.Equal(ChatRole.User, raw[0].Role);
        Assert.Equal(ChatRole.Assistant, raw[1].Role);

        // Source-generated CLI show export must handle the new entry payload graph.
        var showData = SessionAdmin.CreateShowData(SessionsRoot, reopened);
        var showJson = JsonSerializer.Serialize(showData, global::Wait.Cli.Cli.SessionCliJsonContext.Default.SessionShowData);
        Assert.Contains("tool_execution_start", showJson, StringComparison.Ordinal);
        Assert.Contains("session_exit", showJson, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionStore_Open_ToleratesUnknownAndMissingFields_ForNewEntryTypes_AndHalfLine()
    {
        var cwd = Cwd("tolerant");
        Directory.CreateDirectory(cwd);
        string path;
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-tolerant"))
        {
            path = store.FilePath;
        }

        var lines = new[]
        {
            """{"type":"session","version":2,"id":"s-tolerant","timestamp":"2026-12-31T00:00:00.000Z","cwd":"x","title":null,"titleSource":null,"model":null}""",
            """{"type":"message","id":"u1","parentId":null,"timestamp":"2026-12-31T00:00:01.000Z","role":"user","content":[{"type":"text","text":"hi"}]}""",
            """{"type":"tool_execution_start","id":"t1","parentId":"u1","timestamp":"2026-12-31T00:00:02.000Z","toolCallId":"c1","toolName":"shell","startedAt":"2026-12-31T00:00:02.000Z","args":{"command":"echo"},"futureField":123}""",
            """{"type":"session_exit","id":"x1","parentId":"t1","timestamp":"2026-12-31T00:00:03.000Z","reason":"crash","kind":"process_exit","recordedAt":"2026-12-31T00:00:03.000Z","extra":"ignored"}""",
            """{"type":"session_exit","id":"x2","parentId":"x1","timestamp":"2026-12-31T00:00:04.000Z"}""",
            """{"type":"message","id":"broken","role":"user","content":[{"type":"text","t""",
        };
        File.WriteAllLines(path, lines, new UTF8Encoding(false));

        using var reopened = SessionStore.Open(SessionsRoot, "s-tolerant");
        Assert.NotNull(reopened);
        var warning = Assert.Single(reopened!.LoadWarnings);
        Assert.Contains("invalid JSON", warning, StringComparison.Ordinal);
        Assert.Equal(4, reopened.Entries.Count);
        var start = reopened.Entries.Single(e => e.Type == SessionEventTypes.ToolExecutionStart);
        Assert.Equal("c1", start.ToolCallId);
        Assert.Equal("shell", start.ToolName);
        Assert.Equal("echo", start.Args?.Command);
        Assert.True(start.StartedAt > 0);
        var exits = reopened.Entries.Where(e => e.Type == SessionEventTypes.SessionExit).ToArray();
        Assert.Equal(2, exits.Length);
        Assert.Equal("crash", exits[0].Reason);
        Assert.Equal("process_exit", exits[0].Kind);
        Assert.True(exits[0].RecordedAt > 0);
        Assert.Null(exits[1].Reason);
        Assert.Null(exits[1].Kind);
        Assert.Single(reopened.BuildRawMessages());
    }

    [Fact]
    public async Task Runtime_WritesToolExecutionStartBeforeResult_AndRecordsSessionExitOnShutdown()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_1", "shell", JsonSerializer.Serialize(new { command = "echo hi" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Done."));

        await h.SendAsync(PromptJson(3, sid, "run echo"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        await h.SendAsync(PermissionResponse(perm.RootElement.GetProperty("id").GetRawText(), "allow_once"));
        var res = await h.ReadPromptResultAsync(3);
        Assert.Equal("end_turn", res.StopReason);

        var file = Directory.GetFiles(h.SessionRoot, sid + ".jsonl", SearchOption.AllDirectories).Single();
        var docs = ReadLines(file);
        var startIndex = docs.FindIndex(static d => d.GetProperty("type").GetString() == "tool_execution_start");
        var resultIndex = docs.FindIndex(static d =>
            d.GetProperty("type").GetString() == "message" &&
            d.TryGetProperty("role", out var r) &&
            r.GetString() == "toolResult");
        Assert.True(startIndex > 0);
        Assert.True(resultIndex > startIndex, "tool_execution_start must precede the tool_result entry");
        var start = docs[startIndex];
        Assert.Equal("call_1", start.GetProperty("toolCallId").GetString());
        Assert.Equal("shell", start.GetProperty("toolName").GetString());
        Assert.Equal("echo hi", start.GetProperty("args").GetProperty("command").GetString());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", start.GetProperty("startedAt").GetString());

        await h.Sessions.ShutdownAsync(TimeSpan.FromSeconds(3), "eof", "normal");

        using (var reopened = SessionStore.Open(h.SessionRoot, sid))
        {
            Assert.NotNull(reopened);
            var exit = Assert.Single(reopened!.Entries, e => e.Type == SessionEventTypes.SessionExit);
            Assert.Equal("eof", exit.Reason);
            Assert.Equal("normal", exit.Kind);
            Assert.True(exit.RecordedAt > 0);
            Assert.Null(exit.PendingToolCalls);
        }

        Assert.False(File.Exists(SessionLock.GetLockPath(h.SessionRoot, sid)));
        Assert.False(SessionLock.IsLocked(h.SessionRoot, sid));
    }

    [Fact]
    public async Task Runtime_DoesNotWriteToolExecutionStart_WhenPermissionDeniedOrToolUnknown()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        // Denied tool: permission rejected before execution.
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_deny", "shell", JsonSerializer.Serialize(new { command = "echo nope" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Refused."));
        await h.SendAsync(PromptJson(3, sid, "run nope"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        await h.SendAsync(PermissionResponse(perm.RootElement.GetProperty("id").GetRawText(), "reject_once"));
        var denied = await h.ReadPromptResultAsync(3);
        Assert.Equal("end_turn", denied.StopReason);

        // Unknown tool: result is synthesized without execution.
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_unknown", "no_such_tool", "{}"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Done."));
        await h.SendAsync(PromptJson(4, sid, "call unknown"));
        var unknown = await h.ReadPromptResultAsync(4);
        Assert.Equal("end_turn", unknown.StopReason);

        using var reopened = SessionStore.Open(h.SessionRoot, sid);
        Assert.NotNull(reopened);
        Assert.DoesNotContain(reopened!.Entries, e => e.Type == SessionEventTypes.ToolExecutionStart);
    }

    [Fact]
    public async Task SessionLoad_TakesOverStaleLock_AndRepairsInterruptedTurn()
    {
        await using var h = await RealAcpHarness.StartAsync();

        using (var store = SessionStore.Create(h.SessionRoot, h.WorkDirectory, sessionId: "s-resume", model: "fake/test"))
        {
            store.AppendUserMessage("old question");
            store.AppendAssistantMessage(
                null,
                toolCalls: [new SessionToolCall { CallId = "c_resume", Name = "shell", ArgumentsJson = "{\"command\":\"echo should-not-run\"}" }],
                stopReason: "toolUse");
            store.AppendToolExecutionStart("c_resume", "shell", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), command: "echo should-not-run");
            store.AppendSessionExit("eof", "normal", ["c_resume"]);
        }

        // Simulate a crashed host that left a dead-pid stale lock behind.
        var lockPath = SessionLock.GetLockPath(h.SessionRoot, "s-resume");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        File.WriteAllText(
            lockPath,
            """{"pid":2147483647,"startedAt":"2026-12-31T00:00:00.000Z","host":"dead","sessionId":"s-resume"}""");

        await h.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"session/load","params":{"sessionId":"s-resume"}}""");
        using var loadResp = await h.ReadUntilIdAsync(5);
        Assert.False(loadResp.RootElement.TryGetProperty("error", out _));
        Assert.Equal("s-resume", loadResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString());

        var status = SessionLock.Inspect(h.SessionRoot, "s-resume");
        Assert.True(status.Active);
        Assert.Equal(Environment.ProcessId, status.Holder!.Pid);

        using (var reopened = SessionStore.Open(h.SessionRoot, "s-resume"))
        {
            Assert.NotNull(reopened);
            var raw = reopened!.BuildRawMessages();
            ReductionReplayer.ValidateInvariants(raw);
            Assert.Equal(4, raw.Count);
            Assert.Equal(ChatRole.Tool, raw[2].Role);
            var synthetic = Assert.IsType<ToolResultPart>(Assert.Single(raw[2].Parts));
            Assert.Equal("c_resume", synthetic.CallId);
            Assert.True(synthetic.IsError);
            Assert.Equal("[Tool execution interrupted by process exit]", synthetic.Content);
            Assert.Equal(ChatRole.Assistant, raw[3].Role);
            Assert.Contains(
                "[Previous w8 process exited before completing the turn.]",
                Assert.IsType<TextPart>(Assert.Single(raw[3].Parts)).Text);
            var aborted = reopened.Entries.Last(static e => e.Type == SessionEventTypes.Message && e.Role == "assistant");
            Assert.Equal("aborted", aborted.StopReason);
        }

        // Next prompt sends the repaired history to the model and does not replay the old tool.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("resumed"));
        await h.SendAsync(PromptJson(6, "s-resume", "continue"));
        var res = await h.ReadPromptResultAsync(6);
        Assert.Equal("resumed", res.Text);
        Assert.Equal("end_turn", res.StopReason);
        Assert.Single(h.ModelServer.Requests);
        var body = h.ModelServer.Requests[0].Body;
        Assert.Contains("[Tool execution interrupted by process exit]", body);
        Assert.Contains("[Previous w8 process exited before completing the turn.]", body);
        Assert.DoesNotContain(res.Updates, u => u.GetProperty("sessionUpdate").GetString() == "tool_call");

        using var final = SessionStore.Open(h.SessionRoot, "s-resume");
        Assert.NotNull(final);
        Assert.Equal(1, final!.Entries.Count(e => e.Type == SessionEventTypes.ToolExecutionStart));
    }
}
