using System.Text.Json;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class CancelRaceTests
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

    [Fact]
    public async Task CancelImmediatelyAfterPrompt_IsNotLostOrCarriedToNextTurn()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        var cancel = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "session/cancel",
            @params = new { sessionId = sid },
        });

        // Send prompt and cancel back-to-back in one write: the peer must register the turn
        // synchronously before it can read the cancel notification.
        await h.SendAsync($"{PromptJson(3, sid, "slow")}\n{cancel}\n");
        var cancelled = await h.ReadPromptResultAsync(3);
        Assert.Equal("cancelled", cancelled.StopReason);

        // The cancel must not leak into the next turn.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("next ok"));
        await h.SendAsync(PromptJson(4, sid, "next"));
        var next = await h.ReadPromptResultAsync(4);
        Assert.Equal("end_turn", next.StopReason);
        Assert.Equal("next ok", next.Text);
    }
}
