using System.Text.Json;
using Wait.Cli.Session;
using Wait.Tests.Platform;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class EffortConfigOptionTests
{
    [Fact]
    public async Task SessionNew_AdvertisesEffortConfigOption_AndSetOptionAppliesReasoningEffort()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"maxOutput\": 4096",
            "\"maxOutput\": 4096,\n          \"thinking\": { \"efforts\": [\"low\", \"high\", \"max\"] },",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);

        await h.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using (var init = await h.ReadUntilIdAsync(1))
        {
            Assert.False(init.RootElement.TryGetProperty("error", out _));
        }

        await h.SendAsync(
            $$$"""{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        string sid;
        using (var created = await h.ReadUntilIdAsync(2))
        {
            Assert.False(created.RootElement.TryGetProperty("error", out _));
            var result = created.RootElement.GetProperty("result");
            sid = result.GetProperty("sessionId").GetString()!;
            var option = Assert.Single(result.GetProperty("configOptions").EnumerateArray());
            Assert.Equal("effort", option.GetProperty("id").GetString());
            Assert.Equal("thought_level", option.GetProperty("category").GetString());
            Assert.Equal("select", option.GetProperty("type").GetString());
            Assert.Equal("default", option.GetProperty("currentValue").GetString());
            var values = option.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("value").GetString()!).ToArray();
            Assert.Equal(["default", "low", "high", "max"], values);
            var labels = option.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("name").GetString()!).ToArray();
            Assert.Equal(["Provider default", "Low", "High", "Max"], labels);
        }

        var sawConfigUpdate = false;
        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":3,"method":"session/set_config_option","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}},"configId":"effort","value":"low"}}""");
        using (var setOption = await h.ReadUntilIdAsync(3, onFrame: root =>
        {
            if (root.TryGetProperty("method", out var method) && method.GetString() == "session/update")
            {
                var update = root.GetProperty("params").GetProperty("update");
                if (update.TryGetProperty("sessionUpdate", out var kind) &&
                    kind.GetString() == "config_option_update" &&
                    update.GetProperty("configOptions").EnumerateArray().Any(o => o.GetProperty("currentValue").GetString() == "low"))
                {
                    sawConfigUpdate = true;
                }
            }
        }))
        {
            Assert.False(setOption.RootElement.TryGetProperty("error", out _));
            var option = Assert.Single(setOption.RootElement.GetProperty("result").GetProperty("configOptions").EnumerateArray());
            Assert.Equal("low", option.GetProperty("currentValue").GetString());
        }
        Assert.True(sawConfigUpdate, "session/set_config_option must emit config_option_update.");

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Effort reply."));
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 4,
            method = "session/prompt",
            @params = new { sessionId = sid, prompt = new[] { new { type = "text", text = "hello" } } },
        }));
        var reply = await h.ReadPromptResultAsync(4);
        Assert.Equal("end_turn", reply.StopReason);
        Assert.Contains("\"reasoning_effort\":\"low\"", h.ModelServer.Requests[^1].Body);

        // Invalid value / unknown config id are rejected as invalid params.
        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":5,"method":"session/set_config_option","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}},"configId":"effort","value":"ultra"}}""");
        using (var badValue = await h.ReadUntilIdAsync(5))
        {
            var error = badValue.RootElement.GetProperty("error");
            Assert.Equal(-32602, error.GetProperty("code").GetInt32());
            Assert.Contains("Invalid value", error.GetProperty("message").GetString());
        }

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":6,"method":"session/set_config_option","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}},"configId":"nope","value":"low"}}""");
        using (var badId = await h.ReadUntilIdAsync(6))
        {
            var error = badId.RootElement.GetProperty("error");
            Assert.Equal(-32602, error.GetProperty("code").GetInt32());
            Assert.Contains("Unknown config option", error.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task SessionNew_WithoutThinkingEfforts_OmitsConfigOptions()
    {
        await using var h = await RealAcpHarness.StartAsync();
        await h.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using (await h.ReadUntilIdAsync(1))
        {
        }

        await h.SendAsync(
            $$$"""{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        using var created = await h.ReadUntilIdAsync(2);
        Assert.False(created.RootElement.GetProperty("result").TryGetProperty("configOptions", out _));
    }

    [Fact]
    public async Task SameModelReselectKeepsEffort_DefaultResetsAndPersistsThroughReload()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"maxOutput\": 4096",
            "\"maxOutput\": 4096,\n          \"thinking\": { \"efforts\": [\"low\", \"high\", \"max\"] },",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        await h.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using (await h.ReadUntilIdAsync(1))
        {
        }

        await h.SendAsync(
            $$$"""{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        string sid;
        using (var created = await h.ReadUntilIdAsync(2))
        {
            sid = created.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;
        }

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":3,"method":"session/set_config_option","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}},"configId":"effort","value":"low"}}""");
        using (var setLow = await h.ReadUntilIdAsync(3))
        {
            Assert.False(setLow.RootElement.TryGetProperty("error", out _));
        }

        // Reselecting the same model keeps the user-selected effort.
        string? updatedValue = null;
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 4,
            method = "session/set_model",
            @params = new { sessionId = sid, modelId = "fake/test" },
        }));
        using (var reselect = await h.ReadUntilIdAsync(4, onFrame: root =>
        {
            if (root.TryGetProperty("method", out var method) && method.GetString() == "session/update" &&
                root.GetProperty("params").GetProperty("update") is { } update &&
                update.TryGetProperty("sessionUpdate", out var kind) && kind.GetString() == "config_option_update")
            {
                updatedValue = update.GetProperty("configOptions")[0].GetProperty("currentValue").GetString();
            }
        }))
        {
            Assert.False(reselect.RootElement.TryGetProperty("error", out _));
        }

        Assert.Equal("low", updatedValue);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("kept"));
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 5,
            method = "session/prompt",
            @params = new { sessionId = sid, prompt = new[] { new { type = "text", text = "hello" } } },
        }));
        await h.ReadPromptResultAsync(5);
        Assert.Contains("\"reasoning_effort\":\"low\"", h.ModelServer.Requests[^1].Body);

        // Explicitly selecting "Provider default" clears the override and request effort.
        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":6,"method":"session/set_config_option","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}},"configId":"effort","value":"default"}}""");
        using (var reset = await h.ReadUntilIdAsync(6))
        {
            Assert.False(reset.RootElement.TryGetProperty("error", out _));
            var option = Assert.Single(reset.RootElement.GetProperty("result").GetProperty("configOptions").EnumerateArray());
            Assert.Equal("default", option.GetProperty("currentValue").GetString());
        }

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("defaulted"));
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 7,
            method = "session/prompt",
            @params = new { sessionId = sid, prompt = new[] { new { type = "text", text = "again" } } },
        }));
        await h.ReadPromptResultAsync(7);
        Assert.DoesNotContain("\"reasoning_effort\"", h.ModelServer.Requests[^1].Body);

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":8,"method":"session/close","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}}}}""");
        using (var close = await h.ReadUntilIdAsync(8))
        {
            Assert.False(close.RootElement.TryGetProperty("error", out _));
        }

        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":9,"method":"session/load","params":{"sessionId":{{{JsonSerializer.Serialize(sid)}}},"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        using var loaded = await h.ReadUntilIdAsync(9);
        Assert.False(loaded.RootElement.TryGetProperty("error", out _));
        var reloadedOption = Assert.Single(
            loaded.RootElement.GetProperty("result").GetProperty("configOptions").EnumerateArray());
        Assert.Equal("default", reloadedOption.GetProperty("currentValue").GetString());
    }

    [Fact]
    public void SessionStore_TracksAndRestoresLatestModelChangeEffort()
    {
        using var temp = new TempDirectory("w8-effort-store-");
        string sessionId;
        using (var store = SessionStore.Create(temp.Root, temp.Root, model: "fake/test"))
        {
            sessionId = store.SessionId;
            store.AppendModelChange("fake/test", "high");
            store.AppendModelChange("fake/test", "low");
            Assert.Equal("low", store.CurrentEffort);
        }

        using var reopened = SessionStore.Open(temp.Root, sessionId);
        Assert.NotNull(reopened);
        Assert.Equal("low", reopened!.CurrentEffort);
    }
}
