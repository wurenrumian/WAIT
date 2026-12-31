using System.Text.Json;
using Wait.Cli.Session;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SessionProtocolCleanupTests
{
    [Fact]
    public async Task SteeringMethod_IsUnknownMethod_AndSessionMetaHasNoSteering()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        // session/new response has no _meta.steering capability.
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 21,
            method = "session/new",
            @params = new { cwd = h.WorkDirectory, mcpServers = Array.Empty<object>() },
        }));
        using (var resp = await h.ReadUntilIdAsync(21))
        {
            var result = resp.RootElement.GetProperty("result");
            Assert.False(result.TryGetProperty("_meta", out var meta) &&
                         meta.TryGetProperty("steering", out _));
        }

        // Load an existing, non-active session file (an active session is held by its lock).
        const string loadId = "20261231-000000_loadtest";
        using (var stored = SessionStore.Create(h.SessionRoot, h.WorkDirectory, sessionId: loadId, model: "fake/test"))
        {
            stored.AppendUserMessage("hello");
        }

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 22,
            method = "session/load",
            @params = new { sessionId = loadId, cwd = h.WorkDirectory, mcpServers = Array.Empty<object>() },
        }));
        using (var resp = await h.ReadUntilIdAsync(22))
        {
            var result = resp.RootElement.GetProperty("result");
            Assert.False(result.TryGetProperty("_meta", out var meta) &&
                         meta.TryGetProperty("steering", out _));
        }

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 23,
            method = "_session/steering",
            @params = new { sessionId = sid, prompt = "hello" },
        }));
        using (var resp = await h.ReadUntilIdAsync(23))
        {
            var error = resp.RootElement.GetProperty("error");
            Assert.Equal(-32601, error.GetProperty("code").GetInt32());
            Assert.Contains("Method not found", error.GetProperty("message").GetString());
        }
    }
}
