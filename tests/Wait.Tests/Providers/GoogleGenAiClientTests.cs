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

        var expected = new ModelStreamEvent[]
        {
            new TextDeltaEvent("Hel"),
            new TextDeltaEvent("lo"),
            new ThoughtDeltaEvent("consider"),
            new ToolCallStartEvent(0, "call_0", "read"),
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
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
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
}
