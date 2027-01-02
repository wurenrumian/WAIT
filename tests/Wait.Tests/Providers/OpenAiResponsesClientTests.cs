using System.Net;
using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

public sealed class OpenAiResponsesClientTests
{
    [Fact]
    public async Task Streams_Text_Reasoning_ToolCalls_ReasoningItem_Usage_AndCompleted()
    {
        var builder = new StringBuilder();
        void Add(string? eventName, string data)
        {
            if (eventName is not null)
            {
                builder.Append("event: ").Append(eventName).Append('\n');
            }

            builder.Append("data: ").Append(data).Append("\n\n");
        }

        Add("response.output_text.delta", "{\"type\":\"response.output_text.delta\",\"delta\":\"Hi\"}");
        Add("response.reasoning_summary_text.delta", "{\"type\":\"response.reasoning_summary_text.delta\",\"delta\":\"hmm\"}");
        Add("response.output_item.added", "{\"type\":\"response.output_item.added\",\"output_index\":1,\"item\":{\"id\":\"fc_1\",\"type\":\"function_call\",\"call_id\":\"call_9\",\"name\":\"read\",\"arguments\":\"\"}}");
        Add("response.function_call_arguments.delta", "{\"type\":\"response.function_call_arguments.delta\",\"output_index\":1,\"delta\":\"{\\\"path\\\":\"}");
        Add("response.function_call_arguments.delta", "{\"type\":\"response.function_call_arguments.delta\",\"output_index\":1,\"delta\":\"\\\"a\\\"}\"}");
        Add("response.function_call_arguments.done", "{\"type\":\"response.function_call_arguments.done\",\"output_index\":1,\"arguments\":\"{\\\"path\\\":\\\"a\\\"}\"}");
        Add("response.output_item.done", "{\"type\":\"response.output_item.done\",\"output_index\":1,\"item\":{\"id\":\"fc_1\",\"type\":\"function_call\",\"call_id\":\"call_9\",\"name\":\"read\",\"arguments\":\"{\\\"path\\\":\\\"a\\\"}\"}}");
        Add("response.output_item.done", "{\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"id\":\"rs_1\",\"type\":\"reasoning\",\"summary\":[],\"encrypted_content\":\"ENC123\"}}");
        Add("response.completed", "{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":20,\"output_tokens\":7,\"input_tokens_details\":{\"cached_tokens\":2}},\"output\":[{\"id\":\"rs_1\",\"type\":\"reasoning\",\"encrypted_content\":\"ENC123\"},{\"id\":\"fc_1\",\"type\":\"function_call\",\"call_id\":\"call_9\",\"name\":\"read\",\"arguments\":\"{\\\"path\\\":\\\"a\\\"}\"}]}}");

        var handler = new FakeHttpHandler(_ => TestHttp.Sse(builder.ToString()));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-responses",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-responses", auth: null, apiKey: "sk-test"));
        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        Assert.Collection(
            events,
            ev => Assert.Equal(new TextDeltaEvent("Hi"), ev),
            ev => Assert.Equal(new ThoughtDeltaEvent("hmm"), ev),
            ev => Assert.Equal(new ToolCallStartEvent(1, "call_9", "read"), ev),
            ev => Assert.Equal(new ToolCallArgsDeltaEvent(1, "{\"path\":"), ev),
            ev => Assert.Equal(new ToolCallArgsDeltaEvent(1, "\"a\"}"), ev),
            ev => Assert.Equal(new ToolCallEndEvent(1), ev),
            ev =>
            {
                var thinking = Assert.IsType<ThinkingCompletedEvent>(ev);
                Assert.Null(thinking.Signature);
                Assert.NotNull(thinking.EncryptedJson);
                using var json = JsonDocument.Parse(thinking.EncryptedJson!);
                Assert.Equal("ENC123", json.RootElement.GetProperty("encrypted_content").GetString());
                Assert.Equal("rs_1", json.RootElement.GetProperty("id").GetString());
            },
            ev => Assert.Equal(new UsageEvent(20, 7, 2), ev),
            ev => Assert.Equal(new CompletedEvent("tool_use"), ev));

        var captured = Assert.Single(handler.Requests);
        Assert.Equal("https://api.test/v1/responses", captured.Uri.ToString());
        Assert.Equal("Bearer sk-test", captured.Header("Authorization"));
    }

    [Fact]
    public async Task CompletedOutput_Fallback_EmitsReasoning_FunctionCall_AndIncompleteMapsMaxTokens()
    {
        var completed = "{\"type\":\"response.completed\",\"response\":{\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"usage\":{\"input_tokens\":5,\"output_tokens\":2},\"output\":[{\"id\":\"rs_2\",\"type\":\"reasoning\",\"encrypted_content\":\"ENC2\"},{\"id\":\"fc_2\",\"type\":\"function_call\",\"call_id\":\"call_2\",\"name\":\"search\",\"arguments\":\"{\\\"q\\\":\\\"x\\\"}\"}]}}";
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(TestHttp.SseData(completed)));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-responses",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-responses", auth: null, apiKey: "sk-test"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var thinking = Assert.IsType<ThinkingCompletedEvent>(events[0]);
        Assert.Contains("ENC2", thinking.EncryptedJson);
        Assert.Equal(new ToolCallStartEvent(1, "call_2", "search"), events[1]);
        Assert.Equal(new ToolCallArgsDeltaEvent(1, "{\"q\":\"x\"}"), events[2]);
        Assert.Equal(new ToolCallEndEvent(1), events[3]);
        Assert.Equal(new UsageEvent(5, 2), events[4]);
        Assert.Equal(new CompletedEvent("max_tokens"), events[5]);
    }

    [Fact]
    public async Task Request_MultiTurn_EchoesEncryptedReasoning_RawObjectAndMapsInputs()
    {
        HttpResponseMessage Responder(HttpRequestMessage _)
            => TestHttp.Sse(TestHttp.SseData("{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[]}}"));

        var handler = new FakeHttpHandler(Responder);
        using var router = new ModelRouter(handler);

        var encrypted = "{\"type\":\"reasoning\",\"id\":\"rs_1\",\"encrypted_content\":\"ENC123\"}";
        var messages = new List<ChatMessage>
        {
            ProviderFixtures.User("hi"),
            ProviderFixtures.Assistant(
                new ThinkingPart("unsigned old thought"),
                new ThinkingPart("plan", EncryptedData: encrypted),
                new TextPart("saw"),
                new ToolUsePart("call_9", "read", "{\"path\":\"a\"}")),
            ProviderFixtures.Tool("call_9", "data", isError: true),
            ProviderFixtures.User("thanks"),
        };
        var request = ProviderFixtures.Request(
            "openai-responses",
            messages,
            systemPrompt: "sys",
            tools: [new ToolSpec("get_weather", "Get weather", "{\"type\":\"object\",\"properties\":{}}")],
            effort: "high",
            maxOutputTokens: 5000,
            provider: ProviderFixtures.Provider("openai-responses", auth: null, apiKey: "sk-test"));

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var captured = Assert.Single(handler.Requests);
        var json = captured.Json();
        Assert.Equal("model-1", json.GetProperty("model").GetString());
        Assert.Equal("sys", json.GetProperty("instructions").GetString());
        Assert.True(json.GetProperty("stream").GetBoolean());
        Assert.Equal(5000, json.GetProperty("max_output_tokens").GetInt64());
        Assert.Equal("high", json.GetProperty("reasoning").GetProperty("effort").GetString());

        var tool = json.GetProperty("tools")[0];
        Assert.Equal("function", tool.GetProperty("type").GetString());
        Assert.Equal("get_weather", tool.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Object, tool.GetProperty("parameters").ValueKind);

        var input = json.GetProperty("input");
        Assert.Equal(6, input.GetArrayLength());
        Assert.Equal("user", input[0].GetProperty("role").GetString());
        Assert.Equal("hi", input[0].GetProperty("content").GetString());

        Assert.Equal("reasoning", input[1].GetProperty("type").GetString());
        Assert.Equal("rs_1", input[1].GetProperty("id").GetString());
        Assert.Equal("ENC123", input[1].GetProperty("encrypted_content").GetString());

        Assert.Equal("assistant", input[2].GetProperty("role").GetString());
        Assert.Equal("output_text", input[2].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("saw", input[2].GetProperty("content")[0].GetProperty("text").GetString());

        Assert.Equal("function_call", input[3].GetProperty("type").GetString());
        Assert.Equal("call_9", input[3].GetProperty("call_id").GetString());
        Assert.Equal("read", input[3].GetProperty("name").GetString());
        Assert.Equal("{\"path\":\"a\"}", input[3].GetProperty("arguments").GetString());

        Assert.Equal("function_call_output", input[4].GetProperty("type").GetString());
        Assert.Equal("call_9", input[4].GetProperty("call_id").GetString());
        Assert.Equal("Error: data", input[4].GetProperty("output").GetString());

        Assert.Equal("user", input[5].GetProperty("role").GetString());
        Assert.Equal("thanks", input[5].GetProperty("content").GetString());
    }

    [Fact]
    public async Task UserImages_AreSentAsInputImageArray()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("openai-responses"));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-responses",
            [ProviderFixtures.User("look", new ImagePart("image/png", [1, 2, 3]))],
            systemPrompt: string.Empty,
            provider: ProviderFixtures.Provider("openai-responses", auth: null, apiKey: "sk-test"));

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var content = handler.Requests[0].Json().GetProperty("input")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, content.ValueKind);
        Assert.Equal("input_text", content[0].GetProperty("type").GetString());
        Assert.Equal("input_image", content[1].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,AQID", content[1].GetProperty("image_url").GetString());
    }

    [Fact]
    public async Task StreamWithoutCompletedEvent_ThrowsInsteadOfCompleting()
    {
        var sse = TestHttp.SseData("{\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}");
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-responses",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-responses", auth: null, apiKey: "sk-test"));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Contains("response.completed", ex.Message);
    }

    [Fact]
    public async Task ResponseFailed_ThrowsProviderRequestException()
    {
        var failed = "{\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"message\":\"model exploded\",\"code\":\"server_error\"}}}";
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(TestHttp.SseData(failed)));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-responses",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-responses", auth: null, apiKey: "sk-test"));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Contains("model exploded", ex.Message);
        Assert.Equal("server_error", ex.ErrorCode);
    }

    [Fact]
    public async Task CompleteEvent_WithoutStreamOutputIndex_DoesNotDuplicateToolCall()
    {
        var builder = new StringBuilder();
        void Add(string data)
            => builder.Append("data: ").Append(data).Append("\n\n");
        Add("{\"type\":\"response.output_item.added\",\"item\":{\"id\":\"fc_1\",\"type\":\"function_call\",\"call_id\":\"call_9\",\"name\":\"read\",\"arguments\":\"\"}}");
        Add("{\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_1\",\"delta\":\"{\\\"path\\\":\\\"a\\\"}\"}");
        Add("{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[{\"id\":\"msg_1\",\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"hi\"}]},{\"id\":\"rs_1\",\"type\":\"reasoning\",\"encrypted_content\":\"ENC\"},{\"id\":\"fc_1\",\"type\":\"function_call\",\"call_id\":\"call_9\",\"name\":\"read\",\"arguments\":\"{\\\"path\\\":\\\"a\\\"}\"}]}}");

        var handler = new FakeHttpHandler(_ => TestHttp.Sse(builder.ToString()));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-responses",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-responses", auth: null, apiKey: "sk-test"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var start = Assert.Single(events.OfType<ToolCallStartEvent>());
        Assert.Equal(0, start.Index);
        Assert.Equal("call_9", start.CallId);
        Assert.Single(events.OfType<ToolCallArgsDeltaEvent>());
        var end = Assert.Single(events.OfType<ToolCallEndEvent>());
        Assert.Equal(0, end.Index);
        Assert.IsType<CompletedEvent>(events[^1]);
    }

    [Fact]
    public async Task ToolResult_ErrorAndImages_AreSentInFunctionCallOutput()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("openai-responses"));
        using var router = new ModelRouter(handler);
        var messages = new List<ChatMessage>
        {
            ProviderFixtures.Assistant(new ToolUsePart("call_9", "screenshot", "{}")),
            ProviderFixtures.Tool(
                "call_9",
                "failed",
                isError: true,
                images: [new ImagePart("image/png", [1, 2, 3])]),
        };
        var request = ProviderFixtures.Request(
            "openai-responses",
            messages,
            systemPrompt: string.Empty,
            provider: ProviderFixtures.Provider("openai-responses", auth: null, apiKey: "sk-test"));

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var input = handler.Requests[0].Json().GetProperty("input");
        var output = input[1].GetProperty("output");
        Assert.Equal(JsonValueKind.Array, output.ValueKind);
        Assert.Equal("input_text", output[0].GetProperty("type").GetString());
        Assert.Equal("Error: failed", output[0].GetProperty("text").GetString());
        Assert.Equal("input_image", output[1].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,AQID", output[1].GetProperty("image_url").GetString());
    }
}
