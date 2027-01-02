using System.Net;
using System.Text.Json;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

public sealed class OpenAiCompletionsClientTests
{
    [Fact]
    public async Task Streams_Text_Reasoning_FragmentedToolCalls_Usage_AndFinishReason()
    {
        var sse = TestHttp.SseData(
            "{\"choices\":[{\"delta\":{\"reasoning_content\":\"think \"}}]}",
            "{\"choices\":[{\"delta\":{\"content\":\"Hel\"}}]}",
            "{\"choices\":[{\"delta\":{\"content\":\"lo\"}}]}",
            "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"get_\",\"arguments\":\"\"}}]}}]}",
            "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"weather\",\"arguments\":\"\"}}]}}]}",
            "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"city\\\":\"}}]}}]}",
            "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"Paris\\\"}\"}}]}}]}",
            "{\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}",
            "{\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"prompt_tokens_details\":{\"cached_tokens\":3}}}",
            "[DONE]");

        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);

        var provider = ProviderFixtures.Provider(
            "openai-completions",
            baseUrl: "https://api.test/v1/",
            auth: "none",
            apiKey: "sk-should-not-send",
            sessionHeader: "x-session-affinity",
            headers: new Dictionary<string, string> { ["x-custom"] = "yes" });
        var messages = new List<ChatMessage>
        {
            ProviderFixtures.User("hello", new ImagePart("image/png", [1, 2, 3])),
            ProviderFixtures.Assistant(
                new ThinkingPart("old thought"),
                new TextPart("answer"),
                new ToolUsePart("call_0", "read", "{\"path\":\"a.txt\"}")),
            ProviderFixtures.Tool("call_0", "file contents"),
        };
        var tools = new List<ToolSpec>
        {
            new("get_weather", "Get weather", "{\"type\":\"object\",\"properties\":{\"city\":{\"type\":\"string\"}}}"),
        };
        var request = ProviderFixtures.Request(
            "openai-completions",
            messages,
            systemPrompt: "sys",
            tools: tools,
            sessionId: "sess-123",
            effort: "high",
            maxOutputTokens: 8000,
            provider: provider);

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var expected = new ModelStreamEvent[]
        {
            new ThoughtDeltaEvent("think "),
            new TextDeltaEvent("Hel"),
            new TextDeltaEvent("lo"),
            new ToolCallStartEvent(0, "call_1", "get_weather"),
            new ToolCallArgsDeltaEvent(0, "{\"city\":"),
            new ToolCallArgsDeltaEvent(0, "\"Paris\"}"),
            new UsageEvent(10, 5, 3),
            new ToolCallEndEvent(0),
            new CompletedEvent("tool_use"),
        };
        Assert.Equal(expected, events);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("https://api.test/v1/chat/completions", captured.Uri.ToString());
        Assert.Null(captured.Header("Authorization"));
        Assert.Equal("sess-123", captured.Header("x-session-affinity"));
        Assert.Equal("yes", captured.Header("x-custom"));
        Assert.Contains("application/json", captured.Header("Content-Type"));

        var json = captured.Json();
        Assert.Equal("model-1", json.GetProperty("model").GetString());
        Assert.True(json.GetProperty("stream").GetBoolean());
        Assert.True(json.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.Equal(8000, json.GetProperty("max_tokens").GetInt64());
        Assert.Equal("high", json.GetProperty("reasoning_effort").GetString());
        Assert.Equal("auto", json.GetProperty("tool_choice").GetString());

        var tool = json.GetProperty("tools")[0];
        Assert.Equal("function", tool.GetProperty("type").GetString());
        Assert.Equal("get_weather", tool.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("string", tool.GetProperty("function").GetProperty("parameters").GetProperty("properties").GetProperty("city").GetProperty("type").GetString());

        var outbound = json.GetProperty("messages");
        Assert.Equal(4, outbound.GetArrayLength());
        Assert.Equal("system", outbound[0].GetProperty("role").GetString());
        Assert.Equal("sys", outbound[0].GetProperty("content").GetString());

        Assert.Equal("user", outbound[1].GetProperty("role").GetString());
        var content = outbound[1].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, content.ValueKind);
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        Assert.Equal("hello", content[0].GetProperty("text").GetString());
        Assert.Equal("image_url", content[1].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,AQID", content[1].GetProperty("image_url").GetProperty("url").GetString());

        Assert.Equal("assistant", outbound[2].GetProperty("role").GetString());
        Assert.Equal("answer", outbound[2].GetProperty("content").GetString());
        Assert.Equal("old thought", outbound[2].GetProperty("reasoning_content").GetString());
        var call = outbound[2].GetProperty("tool_calls")[0];
        Assert.Equal("call_0", call.GetProperty("id").GetString());
        Assert.Equal("function", call.GetProperty("type").GetString());
        Assert.Equal("read", call.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("{\"path\":\"a.txt\"}", call.GetProperty("function").GetProperty("arguments").GetString());

        Assert.Equal("tool", outbound[3].GetProperty("role").GetString());
        Assert.Equal("call_0", outbound[3].GetProperty("tool_call_id").GetString());
        Assert.Equal("file contents", outbound[3].GetProperty("content").GetString());
    }

    [Fact]
    public async Task LengthFinishReason_MapsToMaxTokens_AndAssistantOnlyMessageHasNullContent()
    {
        var sse = TestHttp.SseData(
            "{\"choices\":[{\"delta\":{\"content\":\"cut\"},\"finish_reason\":\"length\"}]}",
            "[DONE]");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.Assistant(new ToolUsePart("c1", "read", "{}"))],
            systemPrompt: string.Empty,
            provider: ProviderFixtures.Provider("openai-completions", auth: "none", baseUrl: "https://api.test/v1"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        Assert.Equal(
            [new TextDeltaEvent("cut"), new CompletedEvent("max_tokens")],
            events);
        var outbound = handler.Requests[0].Json().GetProperty("messages");
        Assert.Equal(1, outbound.GetArrayLength());
        Assert.Equal("assistant", outbound[0].GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, outbound[0].GetProperty("content").ValueKind);
    }

    [Fact]
    public async Task TightContextWindow_FitsMaxTokensInOutboundBody()
    {
        var sse = TestHttp.SseData(
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}",
            "[DONE]");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var model = ProviderFixtures.Model("openai-completions", maxOutput: 16_000) with { ContextWindow = 5_000 };
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.User(new string('a', 8_000))],
            systemPrompt: string.Empty) with { Model = model };

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var fitted = OutputBudget.FitMaxTokens(request);
        Assert.NotNull(fitted);
        Assert.InRange(fitted.Value, OutputBudget.MinFittedOutputTokens, 15_999);
        Assert.Equal(fitted.Value, handler.Requests[0].Json().GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task StreamWithoutFinishReason_ThrowsInsteadOfCompleting()
    {
        var sse = TestHttp.SseData("{\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-completions", auth: "none", baseUrl: "https://api.test/v1"));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Contains("finish_reason", ex.Message);
    }

    [Fact]
    public async Task FinishReasonAtEof_WithoutDoneMarker_KeepsTrailingUsageAndSingleCompletion()
    {
        var sse = TestHttp.SseData(
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}",
            "{\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5}}");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-completions", auth: "none", baseUrl: "https://api.test/v1"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        Assert.Equal(
            [new TextDeltaEvent("ok"), new UsageEvent(10, 5), new CompletedEvent("end_turn")],
            events);
    }

    [Fact]
    public async Task StreamErrorPayload_ThrowsProviderRequestException()
    {
        var sse = TestHttp.SseData("{\"error\":{\"message\":\"boom\",\"code\":\"rate_limit_exceeded\"}}");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")]);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Contains("boom", ex.Message);
        Assert.Equal("rate_limit_exceeded", ex.ErrorCode);
        Assert.True(ex.Retryable);
    }

    [Fact]
    public async Task MalformedSseJson_ThrowsProviderRequestException()
    {
        var sse = TestHttp.SseData("{not json");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")]);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Contains("Invalid JSON", ex.Message);
    }

    [Fact]
    public async Task HttpError_401_MapsToAuthenticationFailure()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Json(
            "{\"error\":{\"message\":\"bad key\",\"type\":\"invalid_request_error\",\"code\":\"invalid_api_key\"}}",
            HttpStatusCode.Unauthorized));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-completions", auth: null, apiKey: "sk-bad"));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Equal(401, ex.StatusCode);
        Assert.True(ex.IsAuthenticationFailure);
        Assert.False(ex.Retryable);
        Assert.Equal("invalid_api_key", ex.ErrorCode);
        Assert.Contains("bad key", ex.Message);
        Assert.Equal("Bearer sk-bad", handler.Requests[0].Header("Authorization"));
    }

    [Fact]
    public async Task HttpError_429_ParsesRetryAfterMs()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Json(
            "{\"error\":{\"message\":\"slow down\",\"code\":\"rate_limit_exceeded\"}}",
            (HttpStatusCode)429,
            response => response.Headers.TryAddWithoutValidation("retry-after-ms", "1500")));
        using var router = new ModelRouter(handler, timeProvider: new ImmediateTimeProvider());
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-completions", auth: null, apiKey: "sk-key"));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Equal(429, ex.StatusCode);
        Assert.True(ex.Retryable);
        Assert.Equal(1500, ex.RetryAfterMs);
        Assert.False(ex.IsAuthenticationFailure);
    }

    [Fact]
    public async Task HttpError_503_ParsesRetryAfterSeconds()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Json(
            "upstream unavailable",
            HttpStatusCode.ServiceUnavailable,
            response => response.Headers.TryAddWithoutValidation("Retry-After", "2")));
        using var router = new ModelRouter(handler, timeProvider: new ImmediateTimeProvider());
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-completions", auth: null, apiKey: "sk-key"));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Equal(503, ex.StatusCode);
        Assert.True(ex.Retryable);
        Assert.Equal(2000, ex.RetryAfterMs);
    }

    [Fact]
    public async Task StreamingToolName_RepeatedCharacters_NotDropped()
    {
        var sse = TestHttp.SseData(
            "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"she\",\"arguments\":\"\"}}]}}]}",
            "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"1\",\"function\":{\"name\":\"l\",\"arguments\":\"\"}}]}}]}",
            "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"l\",\"arguments\":\"{}\"}}]}}]}",
            "{\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}",
            "[DONE]");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")]);

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var expected = new ModelStreamEvent[]
        {
            new ToolCallStartEvent(0, "call_11", "shell"),
            new ToolCallArgsDeltaEvent(0, "{}"),
            new ToolCallEndEvent(0),
            new CompletedEvent("tool_use"),
        };
        Assert.Equal(expected, events);
    }

    [Fact]
    public async Task ToolResult_ErrorIsAnnotated_AndImagesFollowAsUserBlocks()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("openai-completions"));
        using var router = new ModelRouter(handler);
        var messages = new List<ChatMessage>
        {
            ProviderFixtures.Assistant(new ToolUsePart("call_1", "screenshot", "{}")),
            ProviderFixtures.Tool(
                "call_1",
                "boom",
                isError: true,
                images: [new ImagePart("image/png", [1, 2, 3])]),
        };
        var request = ProviderFixtures.Request(
            "openai-completions",
            messages,
            systemPrompt: string.Empty);

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var outbound = handler.Requests[0].Json().GetProperty("messages");
        Assert.Equal(3, outbound.GetArrayLength());
        Assert.Equal("tool", outbound[1].GetProperty("role").GetString());
        Assert.Equal("Error: boom", outbound[1].GetProperty("content").GetString());
        Assert.Equal("user", outbound[2].GetProperty("role").GetString());
        var imageBlock = outbound[2].GetProperty("content")[0];
        Assert.Equal("image_url", imageBlock.GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,AQID", imageBlock.GetProperty("image_url").GetProperty("url").GetString());
    }
}
