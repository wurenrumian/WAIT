using System.Text.Json;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class AcpModesTests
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

    private static string SetModeJson(int id, string sessionId, string modeId) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "session/set_mode",
            @params = new { sessionId, modeId },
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

    private static string FullAutoConfig() =>
        RealAcpHarness.DefaultConfig.Replace(
            """{ "action": "shell", "resource": "**", "effect": "ask" }""",
            """{ "action": "shell", "resource": "**", "effect": "allow" }""",
            StringComparison.Ordinal);

    private static async Task<string> NewSessionAsync(RealAcpHarness h, List<JsonElement> frames)
    {
        await h.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using var init = await h.ReadUntilIdAsync(1);
        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        while (true)
        {
            var doc = await h.ReadFrameAsync();
            frames.Add(doc.RootElement.Clone());
            var isNew = doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt32() == 2;
            doc.Dispose();
            if (isNew)
            {
                break;
            }
        }

        return frames[^1].GetProperty("result").GetProperty("sessionId").GetString()!;
    }

    private static async Task<List<JsonElement>> SetModeAsync(RealAcpHarness h, int id, string sessionId, string modeId)
    {
        var frames = new List<JsonElement>();
        await h.SendAsync(SetModeJson(id, sessionId, modeId));
        while (true)
        {
            var doc = await h.ReadFrameAsync();
            frames.Add(doc.RootElement.Clone());
            var isResponse = doc.RootElement.TryGetProperty("id", out var respId) && respId.ValueKind == JsonValueKind.Number && respId.GetInt32() == id;
            doc.Dispose();
            if (isResponse)
            {
                break;
            }
        }

        return frames;
    }

    [Fact]
    public async Task SessionNew_AdvertisesFullAndAskModes()
    {
        await using var h = await RealAcpHarness.StartAsync(FullAutoConfig());
        var frames = new List<JsonElement>();
        await NewSessionAsync(h, frames);

        var modes = frames[^1].GetProperty("result").GetProperty("modes");
        Assert.Equal("full", modes.GetProperty("currentModeId").GetString());
        var ids = modes.GetProperty("availableModes").EnumerateArray().Select(m => m.GetProperty("id").GetString()!).ToList();
        Assert.Equal(new[] { "full", "ask" }, ids);
        Assert.All(modes.GetProperty("availableModes").EnumerateArray(), m => Assert.False(string.IsNullOrWhiteSpace(m.GetProperty("name").GetString())));
    }

    [Fact]
    public async Task SetMode_Ask_EmitsUpdate_ForcesApprovalForShellAndEdit_DespiteAllowRules()
    {
        await using var h = await RealAcpHarness.StartAsync(FullAutoConfig());
        var frames = new List<JsonElement>();
        var sid = await NewSessionAsync(h, frames);

        var modeFrames = await SetModeAsync(h, 3, sid, "ask");
        Assert.Contains(modeFrames, f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/update" &&
            f.GetProperty("params").GetProperty("update").GetProperty("sessionUpdate").GetString() == "current_mode_update" &&
            f.GetProperty("params").GetProperty("update").GetProperty("currentModeId").GetString() == "ask");
        Assert.False(modeFrames[^1].TryGetProperty("error", out _));

        // shell (allowed by config) must ask in ask mode.
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_shell", "shell", JsonSerializer.Serialize(new { command = "echo ask-mode" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Shell rejected."));
        await h.SendAsync(PromptJson(5, sid, "run shell"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        var permId = perm.RootElement.GetProperty("id").GetRawText();
        await h.SendAsync(PermissionResponse(permId, "reject_once"));
        var shellRes = await h.ReadPromptResultAsync(5);
        Assert.Equal("end_turn", shellRes.StopReason);
        using var permDoc = JsonDocument.Parse(permId);

        // edit (allowed by config) must also ask in ask mode; allow_once lets it run.
        File.WriteAllText(Path.Combine(h.WorkDirectory, "edit-me.txt"), "old");
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_edit", "edit", JsonSerializer.Serialize(new { path = "edit-me.txt", oldString = "old", newString = "new" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Edited."));
        await h.SendAsync(PromptJson(6, sid, "edit file"));
        using var perm2 = await h.ReadUntilMethodAsync("session/request_permission");
        var permToolCall = perm2.RootElement.GetProperty("params").GetProperty("toolCall");
        var permDiff = permToolCall.GetProperty("content").EnumerateArray()
            .Single(c => c.GetProperty("type").GetString() == "diff");
        Assert.Equal("old", permDiff.GetProperty("oldText").GetString());
        Assert.Equal("new", permDiff.GetProperty("newText").GetString());
        Assert.Equal(Path.Combine(h.WorkDirectory, "edit-me.txt"), permToolCall.GetProperty("locations")[0].GetProperty("path").GetString());
        await h.SendAsync(PermissionResponse(perm2.RootElement.GetProperty("id").GetRawText(), "allow_once"));
        var editRes = await h.ReadPromptResultAsync(6);
        Assert.Equal("end_turn", editRes.StopReason);
        Assert.Equal("new", File.ReadAllText(Path.Combine(h.WorkDirectory, "edit-me.txt")));
    }

    [Fact]
    public async Task AskMode_ReadIsAutoAllowed_AndAllowAlwaysCachesForShell()
    {
        await using var h = await RealAcpHarness.StartAsync(FullAutoConfig());
        var frames = new List<JsonElement>();
        var sid = await NewSessionAsync(h, frames);
        await SetModeAsync(h, 3, sid, "ask");

        File.WriteAllText(Path.Combine(h.WorkDirectory, "note.txt"), "hello-ask-mode");
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_read", "read", JsonSerializer.Serialize(new { path = "note.txt" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Read done."));
        await h.SendAsync(PromptJson(5, sid, "read note"));
        var readRes = await h.ReadPromptResultAsync(5);
        Assert.Equal("end_turn", readRes.StopReason);
        Assert.Contains("hello-ask-mode", h.ModelServer.Requests[^1].Body);

        // Two shell calls: allow_always on the first covers the second in this session.
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_s1", "shell", JsonSerializer.Serialize(new { command = "echo one" })));
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_s2", "shell", JsonSerializer.Serialize(new { command = "echo two" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Both ran."));
        await h.SendAsync(PromptJson(6, sid, "run twice"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        await h.SendAsync(PermissionResponse(perm.RootElement.GetProperty("id").GetRawText(), "allow_always"));
        var bothRes = await h.ReadPromptResultAsync(6);
        Assert.Equal("end_turn", bothRes.StopReason);
        Assert.Equal("Both ran.", bothRes.Text);
        Assert.False(File.Exists(h.ApprovalsPath));

        // A new session in ask mode must prompt again: mode-forced approvals are session-scoped.
        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":7,"method":"session/new","params":{"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        using var newResp = await h.ReadUntilIdAsync(7);
        var sid2 = newResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;
        await SetModeAsync(h, 8, sid2, "ask");
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_s3", "shell", JsonSerializer.Serialize(new { command = "echo three" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Second session ran."));
        await h.SendAsync(PromptJson(9, sid2, "run again"));
        using (var perm2 = await h.ReadUntilMethodAsync("session/request_permission"))
        {
            await h.SendAsync(PermissionResponse(perm2.RootElement.GetProperty("id").GetRawText(), "allow_once"));
        }

        var secondSessionRes = await h.ReadPromptResultAsync(9);
        Assert.Equal("end_turn", secondSessionRes.StopReason);
        Assert.False(File.Exists(h.ApprovalsPath));
    }

    [Fact]
    public async Task FullMode_AutoAllowsShell_WithoutPrompt()
    {
        await using var h = await RealAcpHarness.StartAsync(FullAutoConfig());
        var sid = await h.InitializeAndNewSessionAsync();
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_1", "shell", JsonSerializer.Serialize(new { command = "echo full-mode" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Done."));
        await h.SendAsync(PromptJson(3, sid, "run echo"));
        var res = await h.ReadPromptResultAsync(3);
        Assert.Equal("end_turn", res.StopReason);
        Assert.Contains("full-mode", h.ModelServer.Requests[^1].Body);
    }

    [Fact]
    public async Task AskMode_ExplicitDenyRule_StillDenies()
    {
        var cfg = FullAutoConfig().Replace(
            """{ "action": "edit", "resource": "**", "effect": "allow" }""",
            """{ "action": "edit", "resource": "**", "effect": "deny" }""",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(cfg);
        var frames = new List<JsonElement>();
        var sid = await NewSessionAsync(h, frames);
        await SetModeAsync(h, 3, sid, "ask");

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_edit", "edit", JsonSerializer.Serialize(new { path = "x.txt", oldString = "a", newString = "b" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Denied."));
        await h.SendAsync(PromptJson(5, sid, "edit x"));
        var res = await h.ReadPromptResultAsync(5);
        Assert.Equal("end_turn", res.StopReason);
        Assert.Contains("Permission denied", h.ModelServer.Requests[^1].Body);
    }

    [Fact]
    public async Task SetMode_UnknownMode_ReturnsInvalidParams()
    {
        await using var h = await RealAcpHarness.StartAsync(FullAutoConfig());
        var sid = await h.InitializeAndNewSessionAsync();
        var frames = await SetModeAsync(h, 3, sid, "bogus");
        var response = frames[^1];
        Assert.True(response.TryGetProperty("error", out var error), response.GetRawText());
        Assert.Equal(-32602, error.GetProperty("code").GetInt32());
    }
}
