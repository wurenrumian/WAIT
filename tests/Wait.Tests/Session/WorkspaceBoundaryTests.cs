using System.Text.Json;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class WorkspaceBoundaryTests
{
    private const string ModelsOnlyConfig = """
        {
          "providers": {
            "fake": { "api": "openai-completions", "baseUrl": "{{BASE_URL}}", "auth": "none" }
          },
          "models": {
            "fake/a": {
              "provider": "fake",
              "api": "openai-completions",
              "name": "Fake A",
              "contextWindow": 200000,
              "maxOutput": 4096
            },
            "fake/b": {
              "provider": "fake",
              "api": "openai-completions",
              "name": "Fake B",
              "contextWindow": 200000,
              "maxOutput": 4096
            }
          }
        }
        """;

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

    private static async Task<(string SessionId, string? ModelId)> NewSessionAsync(RealAcpHarness h, int id, string cwd)
    {
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "session/new",
            @params = new { cwd, mcpServers = Array.Empty<object>() },
        }));
        using var response = await h.ReadUntilIdAsync(id);
        if (response.RootElement.TryGetProperty("error", out var error))
        {
            Assert.Fail(error.GetRawText());
        }

        var result = response.RootElement.GetProperty("result");
        var sessionId = result.GetProperty("sessionId").GetString()!;
        string? modelId = null;
        if (result.TryGetProperty("models", out var models) && models.TryGetProperty("currentModelId", out var current))
        {
            modelId = current.GetString();
        }

        return (sessionId, modelId);
    }

    private static void WriteProjectModel(string workspace, string model)
    {
        var dir = Path.Combine(workspace, ".wait");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "config.jsonc"), $$"""{ "model": "{{model}}" }""");
    }

    [Fact]
    public async Task TwoWorkspaces_KeepIndependentModelsAndConfig_AndLoadRejectsCwdMismatch()
    {
        await using var h = await RealAcpHarness.StartAsync(ModelsOnlyConfig, useWorkspaceFactory: true);
        var workspaceA = Path.Combine(h.RootDirectory, "workspace-a");
        var workspaceB = Path.Combine(h.RootDirectory, "workspace-b");
        WriteProjectModel(workspaceA, "fake/a");
        WriteProjectModel(workspaceB, "fake/b");

        await h.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using (await h.ReadUntilIdAsync(1))
        {
        }

        var (sidA, modelA) = await NewSessionAsync(h, 2, workspaceA);
        var (sidB, modelB) = await NewSessionAsync(h, 3, workspaceB);
        Assert.Equal("fake/a", modelA);
        Assert.Equal("fake/b", modelB);

        // Both sessions can run independently; closing A does not disturb B.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("from A"));
        await h.SendAsync(PromptJson(4, sidA, "hello A"));
        Assert.Equal("from A", (await h.ReadPromptResultAsync(4)).Text);

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 5,
            method = "session/close",
            @params = new { sessionId = sidA },
        }));
        using (var close = await h.ReadUntilIdAsync(5))
        {
            Assert.False(close.RootElement.TryGetProperty("error", out _));
        }

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("from B"));
        await h.SendAsync(PromptJson(6, sidB, "hello B"));
        Assert.Equal("from B", (await h.ReadPromptResultAsync(6)).Text);

        // Loading A with B's cwd must fail explicitly instead of mixing configuration and history.
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 7,
            method = "session/load",
            @params = new { sessionId = sidA, cwd = workspaceB, mcpServers = Array.Empty<object>() },
        }));
        using (var load = await h.ReadUntilIdAsync(7))
        {
            Assert.True(load.RootElement.TryGetProperty("error", out var error), load.RootElement.GetRawText());
            Assert.Equal(-32602, error.GetProperty("code").GetInt32());
            Assert.Contains("was created for cwd", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        // Loading A with its own cwd works, and reopening after a config edit picks up the new snapshot.
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 8,
            method = "session/load",
            @params = new { sessionId = sidA, cwd = workspaceA, mcpServers = Array.Empty<object>() },
        }));
        using (var load = await h.ReadUntilIdAsync(8))
        {
            Assert.False(load.RootElement.TryGetProperty("error", out _));
        }

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 9,
            method = "session/close",
            @params = new { sessionId = sidA },
        }));
        using (await h.ReadUntilIdAsync(9))
        {
        }

        WriteProjectModel(workspaceA, "fake/b");
        var (_, refreshedModel) = await NewSessionAsync(h, 10, workspaceA);
        Assert.Equal("fake/b", refreshedModel);
    }
}
