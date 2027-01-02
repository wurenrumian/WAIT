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

        var releaseHeldTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Hold the first model stream open until the test finishes so a fast loopback response
        // can never finish with end_turn before the back-to-back session/cancel frame is read.
        h.ModelServer.EnqueueSseChunksAsync(
            [
                "data: {\"id\":\"chatcmpl-test\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"working...\"},\"finish_reason\":null}]}\n\n",
                "data: {\"id\":\"chatcmpl-test\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
            ],
            async (index, ct) =>
            {
                if (index == 0)
                {
                    await releaseHeldTurn.Task.WaitAsync(ct);
                }
            });

        var cancel = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "session/cancel",
            @params = new { sessionId = sid },
        });

        try
        {
            // Send prompt and cancel back-to-back in one write: the peer must register the turn
            // synchronously before it can read the cancel notification.
            await h.SendAsync($"{PromptJson(3, sid, "slow")}\n{cancel}\n");
            var cancelled = await h.ReadPromptResultAsync(3);
            Assert.Equal("cancelled", cancelled.StopReason);
        }
        finally
        {
            releaseHeldTurn.TrySetResult();
            // If cancel arrived before Turn 1 even reached the model server, drop the unused
            // held script so Turn 2 consumes its own response deterministically.
            h.ModelServer.ClearQueuedSse();
        }

        // The cancel must not leak into the next turn.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("next ok"));
        await h.SendAsync(PromptJson(4, sid, "next"));
        var next = await h.ReadPromptResultAsync(4);
        Assert.Equal("end_turn", next.StopReason);
        Assert.Equal("next ok", next.Text);
    }
}
