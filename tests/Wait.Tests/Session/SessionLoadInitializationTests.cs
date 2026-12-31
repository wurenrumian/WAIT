using System.Text.Json;
using Wait.Cli.Session;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SessionLoadInitializationTests
{
    [Fact]
    public async Task SessionLoad_EmitsAvailableCommandsUpdateBeforeResponse()
    {
        await using var h = await RealAcpHarness.StartAsync();
        const string loadId = "20270101-000000_loadcmds";
        using (var store = SessionStore.Create(h.SessionRoot, h.WorkDirectory, sessionId: loadId, model: "fake/test"))
        {
            store.AppendUserMessage("hello");
        }

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 41,
            method = "session/load",
            @params = new { sessionId = loadId, cwd = h.WorkDirectory, mcpServers = Array.Empty<object>() },
        }));

        var sawCommands = false;
        while (true)
        {
            using var doc = await h.ReadFrameAsync();
            var root = doc.RootElement;
            if (root.TryGetProperty("method", out var method) && method.GetString() == "session/update")
            {
                var update = root.GetProperty("params").GetProperty("update");
                if (update.TryGetProperty("sessionUpdate", out var kind) &&
                    kind.GetString() == "available_commands_update")
                {
                    sawCommands = true;
                    Assert.Contains(
                        update.GetProperty("availableCommands").EnumerateArray(),
                        c => c.GetProperty("name").GetString() == "compact");
                }
            }

            if (root.TryGetProperty("id", out var id) &&
                id.ValueKind == JsonValueKind.Number &&
                id.GetInt32() == 41)
            {
                Assert.False(root.TryGetProperty("error", out _));
                Assert.Equal(loadId, root.GetProperty("result").GetProperty("sessionId").GetString());
                break;
            }
        }

        Assert.True(sawCommands, "session/load must emit available_commands_update.");
    }
}
