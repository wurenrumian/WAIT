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
}
