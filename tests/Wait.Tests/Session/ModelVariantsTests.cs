using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Session;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ModelVariantsTests
{
    private static string VariantConfig() =>
        RealAcpHarness.DefaultConfig.Replace(
            "\"maxOutput\": 4096",
            """
            "maxOutput": 4096,
            "variants": {
              "high": { "effort": "high" },
              "low": { "reasoningEffort": "low" },
              "off": { "effort": "minimal", "disabled": true },
              "quiet": { "textVerbosity": "low" }
            }
            """,
            StringComparison.Ordinal);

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

    private static string SetModelJson(int id, string sessionId, string modelId) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "session/set_model",
            @params = new { sessionId, modelId },
        });

    private static async Task<(string SessionId, JsonElement Result)> OpenSessionAsync(
        RealAcpHarness h,
        int newId = 2)
    {
        await h.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using var init = await h.ReadUntilIdAsync(1);
        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{newId}}},"method":"session/new","params":{"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        using var resp = await h.ReadUntilIdAsync(newId);
        var result = resp.RootElement.GetProperty("result").Clone();
        return (result.GetProperty("sessionId").GetString()!, result);
    }

    [Fact]
    public async Task SessionNew_ExposesEffortVariants_AndSetModelAppliesEffort()
    {
        await using var h = await RealAcpHarness.StartAsync(VariantConfig());
        var (sid, result) = await OpenSessionAsync(h);

        var models = result.GetProperty("models");
        var available = models.GetProperty("availableModels").EnumerateArray()
            .Select(m => m.GetProperty("modelId").GetString())
            .ToList();
        Assert.Contains("fake/test", available);
        Assert.Contains("fake/test:high", available);
        Assert.Contains("fake/test:low", available);
        Assert.DoesNotContain("fake/test:off", available);
        Assert.DoesNotContain("fake/test:quiet", available);
        Assert.Equal("fake/test", models.GetProperty("currentModelId").GetString());

        await h.SendAsync(SetModelJson(3, sid, "fake/test:high"));
        using (var setHigh = await h.ReadUntilIdAsync(3))
        {
            Assert.Equal(
                "fake/test:high",
                setHigh.RootElement.GetProperty("result").GetProperty("modelId").GetString());
        }

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("HIGH"));
        await h.SendAsync(PromptJson(4, sid, "say hi"));
        var high = await h.ReadPromptResultAsync(4);
        Assert.Equal("HIGH", high.Text);
        Assert.Contains("\"reasoning_effort\":\"high\"", h.ModelServer.Requests[^1].Body);

        await h.SendAsync(SetModelJson(5, sid, "fake/test:low"));
        using (var setLow = await h.ReadUntilIdAsync(5))
        {
            Assert.Equal(
                "fake/test:low",
                setLow.RootElement.GetProperty("result").GetProperty("modelId").GetString());
        }

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("LOW"));
        await h.SendAsync(PromptJson(6, sid, "say hi again"));
        var low = await h.ReadPromptResultAsync(6);
        Assert.Equal("LOW", low.Text);
        Assert.Contains("\"reasoning_effort\":\"low\"", h.ModelServer.Requests[^1].Body);

        // Selecting the base model drops the variant effort again.
        await h.SendAsync(SetModelJson(7, sid, "fake/test"));
        using (var setBase = await h.ReadUntilIdAsync(7))
        {
            Assert.Equal(
                "fake/test",
                setBase.RootElement.GetProperty("result").GetProperty("modelId").GetString());
        }

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("BASE"));
        await h.SendAsync(PromptJson(8, sid, "say hi a third time"));
        var baseResult = await h.ReadPromptResultAsync(8);
        Assert.Equal("BASE", baseResult.Text);
        Assert.DoesNotContain("reasoning_effort", h.ModelServer.Requests[^1].Body);

        // Disabled variants stay unselectable.
        await h.SendAsync(SetModelJson(9, sid, "fake/test:off"));
        using (var bad = await h.ReadUntilIdAsync(9))
        {
            Assert.True(bad.RootElement.TryGetProperty("error", out var error));
            Assert.Contains(
                "Unknown ACP model",
                error.GetProperty("data").GetProperty("details").GetString());
        }

        // /model accepts the variant id too.
        await h.SendAsync(PromptJson(10, sid, "/model fake/test:high"));
        var slash = await h.ReadPromptResultAsync(10);
        Assert.Equal("Model set to fake/test:high.", slash.Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("HIGH2"));
        await h.SendAsync(PromptJson(11, sid, "slash high"));
        var afterSlash = await h.ReadPromptResultAsync(11);
        Assert.Equal("HIGH2", afterSlash.Text);
        Assert.Contains("\"reasoning_effort\":\"high\"", h.ModelServer.Requests[^1].Body);
    }

    [Fact]
    public async Task SessionNew_UsesAgentDefaultVariant()
    {
        var config = VariantConfig().Replace(
            """{ "model": "fake/test" }""",
            """{ "model": "fake/test", "variant": "high" }""",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var (sid, result) = await OpenSessionAsync(h);

        Assert.Equal(
            "fake/test:high",
            result.GetProperty("models").GetProperty("currentModelId").GetString());

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("DEFAULT-VARIANT"));
        await h.SendAsync(PromptJson(3, sid, "hi"));
        var reply = await h.ReadPromptResultAsync(3);
        Assert.Equal("DEFAULT-VARIANT", reply.Text);
        Assert.Contains("\"reasoning_effort\":\"high\"", h.ModelServer.Requests[^1].Body);
    }

    [Fact]
    public async Task SessionLoad_RestoresSavedVariantFromHeader()
    {
        await using var h = await RealAcpHarness.StartAsync(VariantConfig());
        const string loadId = "20270101-010101_loadvar";
        using (var store = SessionStore.Create(h.SessionRoot, h.WorkDirectory, sessionId: loadId, model: "fake/test:high"))
        {
            store.AppendUserMessage("hello");
        }

        await h.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using var init = await h.ReadUntilIdAsync(1);
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "session/load",
            @params = new { sessionId = loadId, cwd = h.WorkDirectory, mcpServers = Array.Empty<object>() },
        }));
        using var resp = await h.ReadUntilIdAsync(2);
        Assert.False(resp.RootElement.TryGetProperty("error", out _));
        Assert.Equal(
            "fake/test:high",
            resp.RootElement.GetProperty("result").GetProperty("models").GetProperty("currentModelId").GetString());

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("LOADED"));
        await h.SendAsync(PromptJson(3, loadId, "hi"));
        var reply = await h.ReadPromptResultAsync(3);
        Assert.Equal("LOADED", reply.Text);
        Assert.Contains("\"reasoning_effort\":\"high\"", h.ModelServer.Requests[^1].Body);
    }

    [Fact]
    public void ResolveInitial_RestoresSavedVariant_AndFallsBackWhenRemoved()
    {
        var config = new WaitConfig { Model = "fake/test" };
        var catalog = new ModelCatalog
        {
            DefaultModelId = "fake/test",
            Models =
            [
                new ResolvedModel(
                    "fake/test", "fake", "openai-completions", "Fake Test",
                    200000, 4096, false, false, [],
                    Variants: new Dictionary<string, ModelVariantConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["high"] = new() { Effort = "high" },
                    }),
            ],
        };

        var restored = ModelSelection.ResolveInitial(catalog, config, "fake/test:high");
        Assert.NotNull(restored);
        Assert.Equal("fake/test:high", restored!.AcpId);
        Assert.Equal("high", restored.Effort);

        var removed = ModelSelection.ResolveInitial(catalog, config, "fake/test:missing");
        Assert.NotNull(removed);
        Assert.Equal("fake/test", removed!.AcpId);
        Assert.Null(removed.Effort);
    }
}
