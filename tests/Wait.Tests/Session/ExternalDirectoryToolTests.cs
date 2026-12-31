using System.Text.Json;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ExternalDirectoryToolTests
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

    private static string ConfigWithExternalAsk()
    {
        var config = RealAcpHarness.DefaultConfig
            .Replace(
                "{ \"action\": \"read\", \"resource\": \"**\", \"effect\": \"allow\" },",
                "{ \"action\": \"read\", \"resource\": \"**\", \"effect\": \"allow\" }, " +
                "{ \"action\": \"glob\", \"resource\": \"**\", \"effect\": \"allow\" }, " +
                "{ \"action\": \"grep\", \"resource\": \"**\", \"effect\": \"allow\" }, " +
                "{ \"action\": \"external_directory\", \"resource\": \"**\", \"effect\": \"ask\" },",
                StringComparison.Ordinal)
            .Replace(
                "{ \"action\": \"shell\", \"resource\": \"**\", \"effect\": \"ask\" }",
                "{ \"action\": \"shell\", \"resource\": \"**\", \"effect\": \"allow\" }",
                StringComparison.Ordinal);
        Assert.NotEqual(RealAcpHarness.DefaultConfig, config);
        return config;
    }

    [Fact]
    public async Task GlobGrep_ExternalPath_RequiresExternalDirectoryCheck()
    {
        await using var h = await RealAcpHarness.StartAsync(ConfigWithExternalAsk());
        var sid = await h.InitializeAndNewSessionAsync();
        var outside = Path.Combine(h.RootDirectory, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "a.cs"), "class A {}");

        // glob with an external path must ask for external_directory before running.
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_glob_ext", "glob", JsonSerializer.Serialize(new { pattern = "**/*.cs", path = outside })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("glob-done"));
        await h.SendAsync(PromptJson(3, sid, "glob outside"));
        using (var perm = await h.ReadUntilMethodAsync("session/request_permission"))
        {
            var toolCallId = perm.RootElement.GetProperty("params").GetProperty("toolCall").GetProperty("toolCallId").GetString();
            Assert.Equal("call_glob_ext", toolCallId);
            await h.SendAsync(PermissionResponse(perm.RootElement.GetProperty("id").GetRawText(), "reject_once"));
        }

        var globResult = await h.ReadPromptResultAsync(3);
        Assert.Equal("glob-done", globResult.Text);
        var globBody = h.ModelServer.Requests[^1].Body;
        Assert.Contains("Permission denied: external_directory", globBody);

        // grep with an external path uses the same external_directory gate.
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_grep_ext", "grep", JsonSerializer.Serialize(new { pattern = "class", path = outside })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("grep-done"));
        await h.SendAsync(PromptJson(4, sid, "grep outside"));
        using (var perm = await h.ReadUntilMethodAsync("session/request_permission"))
        {
            var toolCallId = perm.RootElement.GetProperty("params").GetProperty("toolCall").GetProperty("toolCallId").GetString();
            Assert.Equal("call_grep_ext", toolCallId);
            await h.SendAsync(PermissionResponse(perm.RootElement.GetProperty("id").GetRawText(), "reject_once"));
        }

        var grepResult = await h.ReadPromptResultAsync(4);
        Assert.Equal("grep-done", grepResult.Text);
        var grepBody = h.ModelServer.Requests[^1].Body;
        Assert.Contains("Permission denied: external_directory", grepBody);
    }

    [Fact]
    public async Task Shell_ExternalWorkdir_RequiresExternalDirectoryCheck()
    {
        await using var h = await RealAcpHarness.StartAsync(ConfigWithExternalAsk());
        var sid = await h.InitializeAndNewSessionAsync();
        var outside = Path.Combine(h.RootDirectory, "outside-work");
        Directory.CreateDirectory(outside);

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_shell_ext",
            "shell",
            JsonSerializer.Serialize(new { command = "echo hi", workdir = outside })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("shell-done"));
        await h.SendAsync(PromptJson(5, sid, "shell outside"));
        using (var perm = await h.ReadUntilMethodAsync("session/request_permission"))
        {
            var toolCallId = perm.RootElement.GetProperty("params").GetProperty("toolCall").GetProperty("toolCallId").GetString();
            Assert.Equal("call_shell_ext", toolCallId);
            await h.SendAsync(PermissionResponse(perm.RootElement.GetProperty("id").GetRawText(), "reject_once"));
        }

        var result = await h.ReadPromptResultAsync(5);
        Assert.Equal("shell-done", result.Text);
        Assert.Contains("Permission denied: external_directory", h.ModelServer.Requests[^1].Body);
    }
}
