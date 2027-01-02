using System.Text.Json;
using Wait.Cli.Session;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SessionLifecycleTests
{
    [Fact]
    public async Task Initialize_AdvertisesImagePromptAndSessionDeleteCloseCapabilities()
    {
        await using var h = await RealAcpHarness.StartAsync();
        await h.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using var init = await h.ReadUntilIdAsync(1);
        var caps = init.RootElement.GetProperty("result").GetProperty("agentCapabilities");
        Assert.True(caps.GetProperty("promptCapabilities").GetProperty("image").GetBoolean());
        Assert.True(caps.GetProperty("sessionCapabilities").TryGetProperty("delete", out _));
        Assert.True(caps.GetProperty("sessionCapabilities").TryGetProperty("close", out _));
    }

    [Fact]
    public async Task SessionDelete_RemovesLiveSessionLogAndRuntime()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();
        Assert.NotNull(SessionStore.FindSessionFile(h.SessionRoot, sid));

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":3,"method":"session/delete","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}}}}""");
        using (var deleted = await h.ReadUntilIdAsync(3))
        {
            Assert.False(deleted.RootElement.TryGetProperty("error", out _));
        }

        Assert.Null(SessionStore.FindSessionFile(h.SessionRoot, sid));

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":4,"method":"session/prompt","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}},"prompt":[{"type":"text","text":"hi"}]}}""");
        using var prompt = await h.ReadUntilIdAsync(4);
        Assert.True(prompt.RootElement.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task SessionClose_ReleasesRuntimeAndSessionCanBeLoadedAgain()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":3,"method":"session/close","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}}}}""");
        using (var closed = await h.ReadUntilIdAsync(3))
        {
            Assert.False(closed.RootElement.TryGetProperty("error", out _));
        }

        Assert.NotNull(SessionStore.FindSessionFile(h.SessionRoot, sid));

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":4,"method":"session/load","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}},"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        using (var loaded = await h.ReadUntilIdAsync(4))
        {
            Assert.False(loaded.RootElement.TryGetProperty("error", out _));
            Assert.Equal(sid, loaded.RootElement.GetProperty("result").GetProperty("sessionId").GetString());
        }

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Resumed reply."));
        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":5,"method":"session/prompt","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}},"prompt":[{"type":"text","text":"hello again"}]}}""");
        var reply = await h.ReadPromptResultAsync(5);
        Assert.Equal("end_turn", reply.StopReason);
        Assert.Equal("Resumed reply.", reply.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionClose_DuringPermissionWait_CancelsAndSealsBeforeReload(bool notification)
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse("pending", "shell", """{"command":"echo hi"}"""));
        await h.SendAsync(PromptJson(3, sid, "run"));
        using var permission = await h.ReadUntilMethodAsync("session/request_permission");
        var close = $$$"""{"jsonrpc":"2.0","method":"session/close","params":{"sessionId":"{{{sid}}}"}}""";
        if (notification)
        {
            await h.SendAsync(close);
            Assert.Equal("cancelled", (await h.ReadPromptResultAsync(3).WaitAsync(TimeSpan.FromSeconds(5))).StopReason);
            Assert.Null(h.Sessions.GetRuntime(sid));
            // EOF must join a pending close even though the runtime has already been removed.
            await h.Sessions.ShutdownAsync(TimeSpan.FromSeconds(3));
        }
        else
        {
            await h.SendAsync(close.Insert(1, "\"id\":4,"));
            using var reply = await h.ReadUntilIdAsync(4).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(reply.RootElement.TryGetProperty("error", out _));
        }

        Assert.False(SessionLock.IsLocked(h.SessionRoot, sid));
        using var log = SessionStore.Open(h.SessionRoot, sid);
        Assert.NotNull(log);
        Assert.Single(log.Entries, e => e.Type == SessionEventTypes.SessionExit);
        Assert.Contains(log.Entries, e => e.ToolCallId == "pending" && e.Role == "toolResult" && e.IsError == true);
        Assert.Single(h.ModelServer.Requests);
    }

    [Fact]
    public async Task SessionClose_ConcurrentRequestsShareCompletionAndWriteSingleExit()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        var closeJson = $$$"""{"jsonrpc":"2.0","id":%ID%,"method":"session/close","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}}}}""";
        await h.SendAsync(closeJson.Replace("%ID%", "3", StringComparison.Ordinal));
        await h.SendAsync(closeJson.Replace("%ID%", "4", StringComparison.Ordinal));

        var responses = new Dictionary<int, JsonElement>();
        while (responses.Count < 2)
        {
            using var frame = await h.ReadFrameAsync();
            if (frame.RootElement.TryGetProperty("id", out var idProp) &&
                idProp.ValueKind == JsonValueKind.Number &&
                idProp.GetInt32() is var id && id is 3 or 4)
            {
                responses[id] = frame.RootElement.Clone();
            }
        }

        Assert.False(responses[3].TryGetProperty("error", out _));
        Assert.False(responses[4].TryGetProperty("error", out _));

        var file = SessionStore.FindSessionFile(h.SessionRoot, sid);
        Assert.NotNull(file);
        using var store = SessionStore.OpenPath(file!);
        Assert.Single(store.Entries, e => e.Type == SessionEventTypes.SessionExit);
        Assert.False(SessionLock.IsLocked(h.SessionRoot, sid));
    }

    private static string PromptJson(int id, string sessionId, string text) => JsonSerializer.Serialize(new
    {
        jsonrpc = "2.0",
        id,
        method = "session/prompt",
        @params = new { sessionId, prompt = new[] { new { type = "text", text } } },
    });

    private static List<JsonElement> ReadSessionEntries(string path)
    {
        var entries = new List<JsonElement>();
        foreach (var line in SessionTestFile.ReadLines(path).Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var doc = JsonDocument.Parse(line);
            entries.Add(doc.RootElement.Clone());
        }

        return entries;
    }

    [Fact]
    public async Task LocalCommands_AreNotPersistedAsUserTurns_AndReloadHasNoAbortedAssistant()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        await h.SendAsync(PromptJson(3, sid, "/context"));
        Assert.StartsWith("Context window:", (await h.ReadPromptResultAsync(3)).Text);
        await h.SendAsync(PromptJson(4, sid, "/context"));
        Assert.StartsWith("Context window:", (await h.ReadPromptResultAsync(4)).Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("answered"));
        await h.SendAsync(PromptJson(5, sid, "plain question"));
        Assert.Equal("answered", (await h.ReadPromptResultAsync(5)).Text);
        Assert.Single(h.ModelServer.Requests);
        Assert.DoesNotContain("Context window:", h.ModelServer.Requests[0].Body);
        Assert.DoesNotContain("CONTEXT-REPORT", h.ModelServer.Requests[0].Body);

        var path = SessionStore.FindSessionFile(h.SessionRoot, sid)!;
        static bool IsUserMessage(JsonElement entry) =>
            entry.TryGetProperty("type", out var type) && type.GetString() == "message" &&
            entry.TryGetProperty("role", out var role) && role.GetString() == "user";
        Assert.Single(ReadSessionEntries(path), IsUserMessage);

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":6,"method":"session/close","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}}}}""");
        using (var close = await h.ReadUntilIdAsync(6))
        {
            Assert.False(close.RootElement.TryGetProperty("error", out _));
        }

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":7,"method":"session/load","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}},"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        using (var load = await h.ReadUntilIdAsync(7))
        {
            Assert.False(load.RootElement.TryGetProperty("error", out _));
        }

        var after = ReadSessionEntries(path);
        Assert.Single(after, IsUserMessage);
        Assert.DoesNotContain(after, entry =>
            entry.TryGetProperty("type", out var type) && type.GetString() == "message" &&
            entry.TryGetProperty("stopReason", out var stopReason) && stopReason.GetString() == "aborted");
    }

    [Fact]
    public async Task SessionDelete_WhenLockedByAnotherOwner_ReturnsBusyAndKeepsFile()
    {
        await using var h = await RealAcpHarness.StartAsync();
        const string sid = "locked-delete";
        using (var store = SessionStore.Create(h.SessionRoot, h.WorkDirectory, sessionId: sid, model: "fake/test"))
        {
            store.AppendUserMessage("hello");
        }

        Assert.True(SessionLock.TryAcquire(sid, h.SessionRoot, out var holder));
        try
        {
            await h.SendAsync($$$"""{"jsonrpc":"2.0","id":3,"method":"session/delete","params":{"sessionId":"locked-delete"}}""");
            using var busy = await h.ReadUntilIdAsync(3);
            Assert.True(busy.RootElement.TryGetProperty("error", out var error));
            Assert.Equal(-32003, error.GetProperty("code").GetInt32());
            Assert.NotNull(SessionStore.FindSessionFile(h.SessionRoot, sid));
        }
        finally
        {
            holder!.Release();
        }

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":4,"method":"session/delete","params":{"sessionId":"locked-delete"}}""");
        using var deleted = await h.ReadUntilIdAsync(4);
        Assert.False(deleted.RootElement.TryGetProperty("error", out _));
        Assert.Null(SessionStore.FindSessionFile(h.SessionRoot, sid));
    }
}
