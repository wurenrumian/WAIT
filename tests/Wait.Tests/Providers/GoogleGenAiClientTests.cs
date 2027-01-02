using System.Text.Json;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

public sealed class GoogleGenAiClientTests
{
    [Fact]
    public async Task Streams_Text_Thought_FunctionCall_AndUsage()
    {
        var sse = TestHttp.SseData(
            "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Hel\"}]}}]}",
            "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"lo\"},{\"text\":\"consider\",\"thought\":true}]}}]}",
            "{\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"read\",\"args\":{\"path\":\"a.txt\"}}}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":11,\"candidatesTokenCount\":4}}");

        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "google-generative-ai",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("google-generative-ai", baseUrl: "https://api.test/v1beta", auth: null, apiKey: "gemini-key"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var startEvent = Assert.IsType<ToolCallStartEvent>(events[3]);
        Assert.Equal(0, startEvent.Index);
        Assert.Equal("read", startEvent.Name);
        Assert.StartsWith("call_", startEvent.CallId);
        Assert.NotEqual("call_0", startEvent.CallId);

        var expected = new ModelStreamEvent[]
        {
            new TextDeltaEvent("Hel"),
            new TextDeltaEvent("lo"),
            new ThoughtDeltaEvent("consider"),
            new ToolCallStartEvent(0, startEvent.CallId, "read"),
            new ToolCallArgsDeltaEvent(0, "{\"path\":\"a.txt\"}"),
            new ToolCallEndEvent(0),
            new UsageEvent(11, 4),
            new CompletedEvent("tool_use"),
        };
        Assert.Equal(expected, events);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal("https://api.test/v1beta/models/model-1:streamGenerateContent?alt=sse", captured.Uri.ToString());
        Assert.Equal("gemini-key", captured.Header("x-goog-api-key"));
        Assert.Null(captured.Header("Authorization"));
    }

    [Fact]
    public async Task Request_MapsSystem_Contents_Tools_AndGenerationConfig()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("google-generative-ai"));
        using var router = new ModelRouter(handler);
        var messages = new List<ChatMessage>
        {
            ProviderFixtures.User("hello", new ImagePart("image/jpeg", [9, 8, 7])),
            ProviderFixtures.Assistant(
                new ThinkingPart("ignored thought"),
                new TextPart("hi"),
                new ToolUsePart("gcall_1", "read", "{\"path\":\"a\"}")),
            ProviderFixtures.Tool("gcall_1", "content"),
            ProviderFixtures.User("again"),
        };
        var request = ProviderFixtures.Request(
            "google-generative-ai",
            messages,
            systemPrompt: "sys",
            tools: [new ToolSpec("get_weather", "Get weather", "{\"type\":\"object\",\"properties\":{\"city\":{\"type\":\"string\"}}}")],
            effort: "low",
            maxOutputTokens: 2048,
            provider: ProviderFixtures.Provider("google-generative-ai", baseUrl: "https://api.test/v1beta", auth: null, apiKey: "gemini-key"));

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var json = handler.Requests[0].Json();
        Assert.Equal("sys", json.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());

        var contents = json.GetProperty("contents");
        Assert.Equal(3, contents.GetArrayLength());
        Assert.Equal("user", contents[0].GetProperty("role").GetString());
        Assert.Equal("hello", contents[0].GetProperty("parts")[0].GetProperty("text").GetString());
        var inline = contents[0].GetProperty("parts")[1].GetProperty("inlineData");
        Assert.Equal("image/jpeg", inline.GetProperty("mimeType").GetString());
        Assert.Equal("CQgH", inline.GetProperty("data").GetString());

        Assert.Equal("model", contents[1].GetProperty("role").GetString());
        var modelParts = contents[1].GetProperty("parts");
        Assert.Equal("hi", modelParts[0].GetProperty("text").GetString());
        Assert.Equal("read", modelParts[1].GetProperty("functionCall").GetProperty("name").GetString());
        Assert.Equal("a", modelParts[1].GetProperty("functionCall").GetProperty("args").GetProperty("path").GetString());

        Assert.Equal("user", contents[2].GetProperty("role").GetString());
        var functionResponse = contents[2].GetProperty("parts")[0].GetProperty("functionResponse");
        Assert.Equal("read", functionResponse.GetProperty("name").GetString());
        Assert.Equal("content", functionResponse.GetProperty("response").GetProperty("result").GetString());
        Assert.Equal("again", contents[2].GetProperty("parts")[1].GetProperty("text").GetString());

        var declaration = json.GetProperty("tools")[0].GetProperty("functionDeclarations")[0];
        Assert.Equal("get_weather", declaration.GetProperty("name").GetString());
        Assert.Equal("string", declaration.GetProperty("parameters").GetProperty("properties").GetProperty("city").GetProperty("type").GetString());

        var generation = json.GetProperty("generationConfig");
        Assert.Equal(2048, generation.GetProperty("maxOutputTokens").GetInt64());
        Assert.True(generation.GetProperty("thinkingConfig").GetProperty("includeThoughts").GetBoolean());
        Assert.Equal(1024, generation.GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt64());
    }

    [Fact]
    public async Task MaxTokensFinishReason_MapsToMaxTokens()
    {
        var sse = TestHttp.SseData(
            "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"cut\"}]},\"finishReason\":\"MAX_TOKENS\"}]}");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "google-generative-ai",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("google-generative-ai", baseUrl: "https://api.test/v1beta", auth: null, apiKey: "gemini-key"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        Assert.Equal([new TextDeltaEvent("cut"), new CompletedEvent("max_tokens")], events);
    }

    [Fact]
    public async Task StreamWithoutFinishReason_ThrowsInsteadOfCompleting()
    {
        var sse = TestHttp.SseData("{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"partial\"}]}}]}");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "google-generative-ai",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("google-generative-ai", baseUrl: "https://api.test/v1beta", auth: null, apiKey: "gemini-key"));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Contains("finishReason", ex.Message);
    }

    [Fact]
    public async Task StreamErrorPayload_ThrowsProviderRequestException()
    {
        var sse = TestHttp.SseData("{\"error\":{\"code\":429,\"message\":\"quota exceeded\",\"status\":\"RESOURCE_EXHAUSTED\"}}");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "google-generative-ai",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("google-generative-ai", baseUrl: "https://api.test/v1beta", auth: null, apiKey: "gemini-key"));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Contains("quota exceeded", ex.Message);
        Assert.Equal(429, ex.StatusCode);
        Assert.True(ex.Retryable);
    }

    [Fact]
    public async Task MultiTurnToolCalls_HaveUniqueCallIds_AndPreserveTurn1ToolName()
    {
        var sse = TestHttp.SseData(
            "{\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"new_tool\",\"args\":{\"x\":1}}}]},\"finishReason\":\"STOP\"}]}");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var messages = new List<ChatMessage>
        {
            ProviderFixtures.User("hi"),
            ProviderFixtures.Assistant(new ToolUsePart("call_0", "old_tool", "{\"x\":0}")),
            ProviderFixtures.Tool("call_0", "old result"),
        };
        var request = ProviderFixtures.Request(
            "google-generative-ai",
            messages,
            provider: ProviderFixtures.Provider("google-generative-ai", baseUrl: "https://api.test/v1beta", auth: null, apiKey: "gemini-key"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var start = Assert.IsType<ToolCallStartEvent>(events[0]);
        Assert.Equal("new_tool", start.Name);
        Assert.NotEqual("call_0", start.CallId);
        Assert.StartsWith("call_", start.CallId);

        var contents = handler.Requests[0].Json().GetProperty("contents");
        var functionResponse = contents[2].GetProperty("parts")[0].GetProperty("functionResponse");
        Assert.Equal("old_tool", functionResponse.GetProperty("name").GetString());
        Assert.Equal("old result", functionResponse.GetProperty("response").GetProperty("result").GetString());
    }

    [Fact]
    public async Task UsageEvent_IsEmittedBeforeCompletedEvent_WhenUsageArrivesAfterFinishChunk()
    {
        var sse = TestHttp.SseData(
            "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"hi\"}]},\"finishReason\":\"STOP\"}]}",
            "{\"usageMetadata\":{\"promptTokenCount\":7,\"candidatesTokenCount\":3}}");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "google-generative-ai",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("google-generative-ai", baseUrl: "https://api.test/v1beta", auth: null, apiKey: "gemini-key"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var usageIndex = events.FindIndex(e => e is UsageEvent);
        var completedIndex = events.FindIndex(e => e is CompletedEvent);
        Assert.True(usageIndex >= 0);
        Assert.True(completedIndex > usageIndex);
        Assert.Equal(new UsageEvent(7, 3), events[usageIndex]);
        Assert.Equal(new CompletedEvent("end_turn"), events[completedIndex]);
    }

    [Fact]
    public async Task ThinkingBudget_IsCappedByMaxOutputTokens()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("google-generative-ai"));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "google-generative-ai",
            [ProviderFixtures.User("hi")],
            effort: "high",
            maxOutputTokens: 2048,
            provider: ProviderFixtures.Provider("google-generative-ai", baseUrl: "https://api.test/v1beta", auth: null, apiKey: "gemini-key"));

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var thinking = handler.Requests[0].Json().GetProperty("generationConfig").GetProperty("thinkingConfig");
        var budget = thinking.GetProperty("thinkingBudget").GetInt64();
        Assert.InRange(budget, 1024, 2047);
        Assert.True(thinking.GetProperty("includeThoughts").GetBoolean());
    }
}
