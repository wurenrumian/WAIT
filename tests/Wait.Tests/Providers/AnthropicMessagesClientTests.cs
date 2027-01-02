using System.Net;
using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

public sealed class AnthropicMessagesClientTests
{
    private static string SseEvent(string eventName, string data)
        => $"event: {eventName}\ndata: {data}\n\n";

    [Fact]
    public async Task Streams_ThinkingSignature_ToolUse_AndUsage()
    {
        var builder = new StringBuilder();
        builder.Append(SseEvent("message_start", "{\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"usage\":{\"input_tokens\":12,\"output_tokens\":1}}}"));
        builder.Append(SseEvent("content_block_start", "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}"));
        builder.Append(SseEvent("content_block_delta", "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"plan\"}}"));
        builder.Append(SseEvent("content_block_delta", "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"SIG\"}}"));
        builder.Append(SseEvent("content_block_delta", "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"==\"}}"));
        builder.Append(SseEvent("content_block_stop", "{\"type\":\"content_block_stop\",\"index\":0}"));
        builder.Append(SseEvent("content_block_start", "{\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}"));
        builder.Append(SseEvent("content_block_delta", "{\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"Hi\"}}"));
        builder.Append(SseEvent("content_block_stop", "{\"type\":\"content_block_stop\",\"index\":1}"));
        builder.Append(SseEvent("content_block_start", "{\"type\":\"content_block_start\",\"index\":2,\"content_block\":{\"type\":\"tool_use\",\"id\":\"tu_1\",\"name\":\"read\",\"input\":{}}}"));
        builder.Append(SseEvent("content_block_delta", "{\"type\":\"content_block_delta\",\"index\":2,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"p\\\":\"}}"));
        builder.Append(SseEvent("content_block_delta", "{\"type\":\"content_block_delta\",\"index\":2,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"1}\"}}"));
        builder.Append(SseEvent("content_block_stop", "{\"type\":\"content_block_stop\",\"index\":2}"));
        builder.Append(SseEvent("message_delta", "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":9}}"));
        builder.Append(SseEvent("message_stop", "{\"type\":\"message_stop\"}"));

        var handler = new FakeHttpHandler(_ => TestHttp.Sse(builder.ToString()));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "anthropic-messages",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("anthropic-messages", auth: null, apiKey: "sk-ant"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var expected = new ModelStreamEvent[]
        {
            new ThoughtDeltaEvent("plan"),
            new ThinkingCompletedEvent("SIG=="),
            new TextDeltaEvent("Hi"),
            new ToolCallStartEvent(2, "tu_1", "read"),
            new ToolCallArgsDeltaEvent(2, "{\"p\":"),
            new ToolCallArgsDeltaEvent(2, "1}"),
            new ToolCallEndEvent(2),
            new UsageEvent(12, 9),
            new CompletedEvent("tool_use"),
        };
        Assert.Equal(expected, events);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal("https://api.test/v1/messages", captured.Uri.ToString());
        Assert.Equal("sk-ant", captured.Header("x-api-key"));
        Assert.Equal("2023-06-01", captured.Header("anthropic-version"));
        Assert.Contains("application/json", captured.Header("Content-Type"));
        Assert.Null(captured.Header("Authorization"));
    }

    [Fact]
    public async Task CacheUsage_NormalizesInputTotal_WithoutDoubleCountingCacheTokens()
    {
        var builder = new StringBuilder();
        builder.Append(SseEvent(
            "message_start",
            "{\"type\":\"message_start\",\"message\":{\"id\":\"m_1\",\"usage\":{\"input_tokens\":7,\"cache_read_input_tokens\":3,\"cache_creation_input_tokens\":2}}}"));
        builder.Append(SseEvent(
            "content_block_delta",
            "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"ok\"}}"));
        builder.Append(SseEvent(
            "message_delta",
            "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":5}}"));
        builder.Append(SseEvent("message_stop", "{\"type\":\"message_stop\"}"));
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(builder.ToString()));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "anthropic-messages",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("anthropic-messages", auth: null, apiKey: "sk-ant"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var usage = Assert.Single(events.OfType<UsageEvent>());
        Assert.Equal(new UsageEvent(12, 5, 3, 2), usage);
        var sessionUsage = Wait.Cli.Session.SessionUsage.From(usage);
        Assert.Equal(12, sessionUsage.Input);
        Assert.Equal(17, sessionUsage.TotalTokens);
        Assert.Equal(3, sessionUsage.CacheRead);
        Assert.Equal(2, sessionUsage.CacheWrite);
    }

    [Fact]
    public async Task Request_MergesConsecutiveRoles_AndMapsBlocksToAnthropicShape()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("anthropic-messages"));
        using var router = new ModelRouter(handler);
        var messages = new List<ChatMessage>
        {
            ProviderFixtures.User("one"),
            ProviderFixtures.Tool("tu_1", "ok"),
            ProviderFixtures.User("two"),
            ProviderFixtures.Assistant(
                new ThinkingPart("unsigned", null),
                new ThinkingPart("plan", "SIG=="),
                new TextPart("calling"),
                new ToolUsePart("tu_1", "read", "{\"path\":\"a\"}")),
            ProviderFixtures.Assistant(new TextPart("next")),
            ProviderFixtures.User("three"),
        };
        var request = ProviderFixtures.Request(
            "anthropic-messages",
            messages,
            systemPrompt: "sys",
            tools: [new ToolSpec("read", "Read file", "{\"type\":\"object\",\"properties\":{}}")],
            effort: "high",
            maxOutputTokens: 20_000,
            provider: ProviderFixtures.Provider("anthropic-messages", auth: null, apiKey: "sk-ant"));

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var json = handler.Requests[0].Json();
        Assert.Equal("model-1", json.GetProperty("model").GetString());
        Assert.Equal(20_000, json.GetProperty("max_tokens").GetInt64());
        Assert.Equal("sys", json.GetProperty("system").GetString());
        Assert.True(json.GetProperty("stream").GetBoolean());
        Assert.Equal("enabled", json.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal(8192, json.GetProperty("thinking").GetProperty("budget_tokens").GetInt64());

        var tool = json.GetProperty("tools")[0];
        Assert.Equal("read", tool.GetProperty("name").GetString());
        Assert.Equal("Read file", tool.GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Object, tool.GetProperty("input_schema").ValueKind);

        var outbound = json.GetProperty("messages");
        Assert.Equal(3, outbound.GetArrayLength());
        Assert.Equal("user", outbound[0].GetProperty("role").GetString());
        Assert.Equal("assistant", outbound[1].GetProperty("role").GetString());
        Assert.Equal("user", outbound[2].GetProperty("role").GetString());

        var firstBlocks = outbound[0].GetProperty("content");
        Assert.Equal(3, firstBlocks.GetArrayLength());
        Assert.Equal("text", firstBlocks[0].GetProperty("type").GetString());
        Assert.Equal("one", firstBlocks[0].GetProperty("text").GetString());
        Assert.Equal("tool_result", firstBlocks[1].GetProperty("type").GetString());
        Assert.Equal("tu_1", firstBlocks[1].GetProperty("tool_use_id").GetString());
        Assert.Equal("ok", firstBlocks[1].GetProperty("content").GetString());
        Assert.False(firstBlocks[1].TryGetProperty("is_error", out _));
        Assert.Equal("two", firstBlocks[2].GetProperty("text").GetString());

        var assistantBlocks = outbound[1].GetProperty("content");
        Assert.Equal(4, assistantBlocks.GetArrayLength());
        Assert.Equal("thinking", assistantBlocks[0].GetProperty("type").GetString());
        Assert.Equal("plan", assistantBlocks[0].GetProperty("thinking").GetString());
        Assert.Equal("SIG==", assistantBlocks[0].GetProperty("signature").GetString());
        Assert.Equal("text", assistantBlocks[1].GetProperty("type").GetString());
        Assert.Equal("calling", assistantBlocks[1].GetProperty("text").GetString());
        Assert.Equal("tool_use", assistantBlocks[2].GetProperty("type").GetString());
        Assert.Equal("tu_1", assistantBlocks[2].GetProperty("id").GetString());
        Assert.Equal("read", assistantBlocks[2].GetProperty("name").GetString());
        Assert.Equal("a", assistantBlocks[2].GetProperty("input").GetProperty("path").GetString());
        Assert.Equal("next", assistantBlocks[3].GetProperty("text").GetString());

        var lastBlocks = outbound[2].GetProperty("content");
        Assert.Equal(1, lastBlocks.GetArrayLength());
        Assert.Equal("three", lastBlocks[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Request_ToolResultWithImagesAndError_AndDefaultsWithoutEffort()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("anthropic-messages"));
        using var router = new ModelRouter(handler);
        var messages = new List<ChatMessage>
        {
            ProviderFixtures.Assistant(new ToolUsePart("tu_2", "run", "not json")),
            ProviderFixtures.Tool("tu_2", "failed", isError: true, images: [new ImagePart("image/png", [1, 2, 3])]),
        };
        var request = ProviderFixtures.Request(
            "anthropic-messages",
            messages,
            systemPrompt: string.Empty,
            provider: ProviderFixtures.Provider("anthropic-messages", auth: null, apiKey: "sk-ant"));

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var json = handler.Requests[0].Json();
        Assert.Equal(4096, json.GetProperty("max_tokens").GetInt64());
        Assert.False(json.TryGetProperty("thinking", out _));
        Assert.False(json.TryGetProperty("system", out _));

        var outbound = json.GetProperty("messages");
        Assert.Equal("not json", outbound[0].GetProperty("content")[0].GetProperty("input").GetProperty("_raw").GetString());

        var toolResult = outbound[1].GetProperty("content")[0];
        Assert.Equal("tool_result", toolResult.GetProperty("type").GetString());
        Assert.True(toolResult.GetProperty("is_error").GetBoolean());
        var blocks = toolResult.GetProperty("content");
        Assert.Equal(JsonValueKind.Array, blocks.ValueKind);
        Assert.Equal("failed", blocks[0].GetProperty("text").GetString());
        Assert.Equal("image", blocks[1].GetProperty("type").GetString());
        Assert.Equal("base64", blocks[1].GetProperty("source").GetProperty("type").GetString());
        Assert.Equal("image/png", blocks[1].GetProperty("source").GetProperty("media_type").GetString());
        Assert.Equal("AQID", blocks[1].GetProperty("source").GetProperty("data").GetString());
    }

    [Fact]
    public async Task StreamWithoutMessageStop_ThrowsInsteadOfCompleting()
    {
        var sse = SseEvent(
            "content_block_delta",
            "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"partial\"}}");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "anthropic-messages",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("anthropic-messages", auth: null, apiKey: "sk-ant"));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Contains("message_stop", ex.Message);
    }

    [Fact]
    public async Task ErrorEvent_ThrowsProviderRequestException()
    {
        var sse = SseEvent("error", "{\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "anthropic-messages",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("anthropic-messages", auth: null, apiKey: "sk-ant"));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Contains("Overloaded", ex.Message);
        Assert.Equal("overloaded_error", ex.ErrorCode);
        Assert.True(ex.Retryable);
    }

    [Fact]
    public async Task AuthNone_OmitsApiKeyHeader_AndHttp401MapsAuthFailure()
    {
        var noneHandler = new FakeHttpHandler(_ => TestHttp.ValidSse("anthropic-messages"));
        using (var router = new ModelRouter(noneHandler))
        {
            var request = ProviderFixtures.Request(
                "anthropic-messages",
                [ProviderFixtures.User("hi")],
                provider: ProviderFixtures.Provider("anthropic-messages", auth: "none", apiKey: "sk-ignored"));
            await ProviderFixtures.CollectAsync(router.StreamAsync(request));
            Assert.Null(noneHandler.Requests[0].Header("x-api-key"));
            Assert.Equal("2023-06-01", noneHandler.Requests[0].Header("anthropic-version"));
        }

        var failHandler = new FakeHttpHandler(_ => TestHttp.Json(
            "{\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key\"}}",
            HttpStatusCode.Unauthorized));
        using (var router = new ModelRouter(failHandler))
        {
            var request = ProviderFixtures.Request(
                "anthropic-messages",
                [ProviderFixtures.User("hi")],
                provider: ProviderFixtures.Provider("anthropic-messages", auth: null, apiKey: "sk-bad"));
            var ex = await Assert.ThrowsAsync<ProviderRequestException>(
                async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
            Assert.True(ex.IsAuthenticationFailure);
            Assert.Equal(401, ex.StatusCode);
            Assert.Equal("authentication_error", ex.ErrorCode);
        }
    }

    [Fact]
    public async Task RedactedThinking_IsReplayedOnNextTurn()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("anthropic-messages"));
        using var router = new ModelRouter(handler);
        const string redacted = "{\"type\":\"redacted_thinking\",\"data\":\"ENCRYPTED_BLOB\"}";
        var messages = new List<ChatMessage>
        {
            ProviderFixtures.User("secret question"),
            ProviderFixtures.Assistant(
                new ThinkingPart(string.Empty, EncryptedData: redacted),
                new TextPart("answer")),
        };
        var request = ProviderFixtures.Request(
            "anthropic-messages",
            messages,
            systemPrompt: string.Empty,
            provider: ProviderFixtures.Provider("anthropic-messages", auth: null, apiKey: "sk-ant"));

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var outbound = handler.Requests[0].Json().GetProperty("messages");
        var assistantBlocks = outbound[1].GetProperty("content");
        Assert.Equal("redacted_thinking", assistantBlocks[0].GetProperty("type").GetString());
        Assert.Equal("ENCRYPTED_BLOB", assistantBlocks[0].GetProperty("data").GetString());
        Assert.Equal("answer", assistantBlocks[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task ToolCallEndEvent_PrecedesCompletedEvent()
    {
        var builder = new StringBuilder();
        builder.Append(SseEvent("content_block_start", "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"tu_9\",\"name\":\"read\",\"input\":{}}}"));
        builder.Append(SseEvent("content_block_delta", "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{}\"}}"));
        builder.Append(SseEvent("message_delta", "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":3}}"));
        builder.Append(SseEvent("message_stop", "{\"type\":\"message_stop\"}"));
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(builder.ToString()));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "anthropic-messages",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("anthropic-messages", auth: null, apiKey: "sk-ant"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var endIndex = events.FindIndex(e => e is ToolCallEndEvent);
        var completedIndex = events.FindIndex(e => e is CompletedEvent);
        Assert.True(endIndex >= 0);
        Assert.True(completedIndex > endIndex);
        Assert.Single(events.OfType<ToolCallEndEvent>());
    }
}
