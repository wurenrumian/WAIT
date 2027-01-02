using System.Text.Json;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class AlwaysAllowPersistenceTests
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
    public async Task AllowAlways_AutoAllowsSameTool_InNewSessionOfSameWorkspace_AndStoresUserSide()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid1 = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_a", "shell", JsonSerializer.Serialize(new { command = "echo one" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("First."));
        await h.SendAsync(PromptJson(3, sid1, "run one"));
        using (var perm = await h.ReadUntilMethodAsync("session/request_permission"))
        {
            await h.SendAsync(PermissionResponse(
                perm.RootElement.GetProperty("id").GetRawText(), "allow_always"));
        }

        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("end_turn", first.StopReason);
        Assert.Equal("First.", first.Text);

        Assert.True(File.Exists(h.ApprovalsPath));
        Assert.False(File.Exists(Path.Combine(h.WorkDirectory, ".wait", "always-allow.json")));
        using (var doc = JsonDocument.Parse(File.ReadAllText(h.ApprovalsPath)))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("version").GetInt32());
            var entry = Assert.Single(doc.RootElement.GetProperty("entries").EnumerateArray());
            Assert.Equal(Path.GetFullPath(h.WorkDirectory), entry.GetProperty("workspace").GetString());
            Assert.Equal("shell", entry.GetProperty("action").GetString());
            Assert.Equal("shell", entry.GetProperty("tool").GetString());
        }

        // Second session in the same workspace: the persisted allow_always covers shell without asking.
        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":4,"method":"session/new","params":{"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        using var newResp = await h.ReadUntilIdAsync(4);
        var sid2 = newResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_b", "shell", JsonSerializer.Serialize(new { command = "echo two" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Second."));
        await h.SendAsync(PromptJson(5, sid2, "run two"));
        var second = await h.ReadPromptResultAsync(5);

        Assert.Equal("end_turn", second.StopReason);
        Assert.Equal("Second.", second.Text);
        Assert.Contains("echo two", h.ModelServer.Requests[^1].Body);
    }

    [Fact]
    public async Task LegacyProjectAlwaysAllowFile_IsIgnored()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var legacyDir = Path.Combine(h.WorkDirectory, ".wait");
        Directory.CreateDirectory(legacyDir);
        File.WriteAllText(
            Path.Combine(legacyDir, "always-allow.json"),
            """{ "version": 1, "entries": [{ "action": "shell", "tool": "shell" }] }""");
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_legacy", "shell", JsonSerializer.Serialize(new { command = "echo legacy" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Ran."));
        await h.SendAsync(PromptJson(3, sid, "run legacy"));
        using (var perm = await h.ReadUntilMethodAsync("session/request_permission"))
        {
            await h.SendAsync(PermissionResponse(
                perm.RootElement.GetProperty("id").GetRawText(), "allow_once"));
        }

        var result = await h.ReadPromptResultAsync(3);
        Assert.Equal("end_turn", result.StopReason);
        Assert.Contains("echo legacy", h.ModelServer.Requests[^1].Body);
    }
}
