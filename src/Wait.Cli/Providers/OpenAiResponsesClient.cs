using System.Text;
using System.Text.Json;

namespace Wait.Cli.Providers;

/// <summary>OpenAI Responses API streaming client (POST /responses).</summary>
internal sealed class OpenAiResponsesClient(HttpClient http, TimeProvider timeProvider) : SseProviderClientBase(http, timeProvider)
{
    protected override string Api => ProviderAuth.OpenAiResponsesApi;

    protected override string DefaultBaseUrl => ProviderAuth.DefaultOpenAiBaseUrl;

    protected override string BuildEndpoint(ModelRequest request, string baseUrl)
        => baseUrl + "/responses";

    protected override void ApplyAuth(HttpRequestMessage request, HttpContent content, string? apiKey)
    {
        if (apiKey is not null)
        {
            ProviderTransport.SetHeader(request, content, "Authorization", "Bearer " + apiKey);
        }
    }

    protected override IProviderStreamSession CreateSession() => new Session();

    private sealed class Session : IProviderStreamSession
    {
        private readonly StreamState _state = new();

        public void ProcessSseEvent(SseEvent sse, JsonElement root, List<ModelStreamEvent> events)
        {
            var eventType = ProviderJsonHelpers.TryGetString(root, "type") ?? sse.Event;
            switch (eventType)
            {
                case "response.output_text.delta":
                {
                    var delta = GetDelta(root);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        events.Add(new TextDeltaEvent(delta));
                    }

                    break;
                }

                case "response.reasoning_summary_text.delta":
                case "response.reasoning_text.delta":
                case "response.reasoning.delta":
                {
                    var delta = GetDelta(root);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        events.Add(new ThoughtDeltaEvent(delta));
                    }

                    break;
                }

                case "response.output_item.added":
                {
                    if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
                    {
                        break;
                    }

                    if (ProviderJsonHelpers.TryGetString(item, "type") != "function_call")
                    {
                        break;
                    }

                    var index = ResolveItemIndex(root, item, _state);
                    var tool = GetOrCreateTool(_state, index);
                    var callId = ProviderJsonHelpers.TryGetString(item, "call_id") ?? ProviderJsonHelpers.TryGetString(item, "id");
                    if (!string.IsNullOrEmpty(callId))
                    {
                        tool.CallId = callId;
                    }

                    var name = ProviderJsonHelpers.TryGetString(item, "name");
                    if (!string.IsNullOrEmpty(name))
                    {
                        tool.Name = name;
                    }

                    _state.HasToolCall = true;
                    if (!tool.Started)
                    {
                        tool.Started = true;
                        events.Add(new ToolCallStartEvent(index, tool.CallId, tool.Name));
                        var pending = TakePendingArgs(tool);
                        if (pending is not null)
                        {
                            events.Add(new ToolCallArgsDeltaEvent(index, pending));
                        }
                    }

                    break;
                }

                case "response.function_call_arguments.delta":
                {
                    var delta = ProviderJsonHelpers.TryGetString(root, "delta") ?? ProviderJsonHelpers.TryGetString(root, "arguments");
                    if (string.IsNullOrEmpty(delta))
                    {
                        break;
                    }

                    var index = ResolveDeltaIndex(root, _state);
                    var tool = GetOrCreateTool(_state, index);
                    _state.HasToolCall = true;
                    if (tool.Started)
                    {
                        tool.ArgsStreamed = true;
                        events.Add(new ToolCallArgsDeltaEvent(index, delta));
                    }
                    else
                    {
                        tool.PendingArgs ??= new StringBuilder();
                        tool.PendingArgs.Append(delta);
                    }

                    break;
                }

                case "response.function_call_arguments.done":
                {
                    var arguments = ProviderJsonHelpers.TryGetString(root, "arguments");
                    if (string.IsNullOrEmpty(arguments))
                    {
                        break;
                    }

                    var index = ResolveDeltaIndex(root, _state);
                    var tool = GetOrCreateTool(_state, index);
                    _state.HasToolCall = true;
                    if (tool.Started)
                    {
                        if (!tool.ArgsStreamed)
                        {
                            tool.ArgsStreamed = true;
                            events.Add(new ToolCallArgsDeltaEvent(index, arguments));
                        }
                    }
                    else
                    {
                        // The done payload carries the complete arguments string; prefer it over partial deltas.
                        tool.PendingArgs = new StringBuilder(arguments);
                    }

                    break;
                }

                case "response.output_item.done":
                {
                    if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
                    {
                        break;
                    }

                    var itemType = ProviderJsonHelpers.TryGetString(item, "type");
                    if (itemType == "reasoning")
                    {
                        var itemId = ProviderJsonHelpers.TryGetString(item, "id");
                        if (!string.IsNullOrEmpty(itemId))
                        {
                            _state.ReasoningItemIds.Add(itemId);
                        }

                        events.Add(new ThinkingCompletedEvent(null, item.GetRawText()));
                    }
                    else if (itemType == "function_call")
                    {
                        var index = ResolveItemIndex(root, item, _state);
                        var tool = GetOrCreateTool(_state, index);
                        _state.HasToolCall = true;
                        var callId = ProviderJsonHelpers.TryGetString(item, "call_id") ?? ProviderJsonHelpers.TryGetString(item, "id");
                        if (!string.IsNullOrEmpty(callId))
                        {
                            tool.CallId = callId;
                        }

                        var name = ProviderJsonHelpers.TryGetString(item, "name");
                        if (!string.IsNullOrEmpty(name))
                        {
                            tool.Name = name;
                        }

                        if (!tool.Started)
                        {
                            tool.Started = true;
                            events.Add(new ToolCallStartEvent(index, tool.CallId, tool.Name));
                        }

                        var pending = TakePendingArgs(tool);
                        if (pending is not null)
                        {
                            events.Add(new ToolCallArgsDeltaEvent(index, pending));
                        }

                        if (!tool.ArgsStreamed)
                        {
                            var arguments = ProviderJsonHelpers.TryGetString(item, "arguments");
                            if (!string.IsNullOrEmpty(arguments))
                            {
                                tool.ArgsStreamed = true;
                                events.Add(new ToolCallArgsDeltaEvent(index, arguments));
                            }
                        }

                        if (!tool.Ended)
                        {
                            tool.Ended = true;
                            events.Add(new ToolCallEndEvent(index));
                        }
                    }

                    break;
                }

                case "response.completed":
                case "response.incomplete":
                {
                    if (_state.Completed)
                    {
                        break;
                    }

                    foreach (var completionEvent in CompleteResponse(_state, root, eventType == "response.incomplete"))
                    {
                        events.Add(completionEvent);
                    }

                    break;
                }

                case "response.failed":
                {
                    var failure = root.TryGetProperty("response", out var failedResponse) && failedResponse.ValueKind == JsonValueKind.Object
                        ? failedResponse
                        : root;
                    if (failure.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        throw ProviderErrorParser.CreateStreamError(error);
                    }

                    var status = ProviderJsonHelpers.TryGetString(failure, "status");
                    throw new ProviderRequestException(status is null ? "Provider response failed" : $"Provider response failed ({status})");
                }

                case "error":
                {
                    var error = root.TryGetProperty("error", out var errorObject) && errorObject.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                        ? errorObject
                        : root;
                    throw ProviderErrorParser.CreateStreamError(error);
                }
            }
        }

        public void Complete(List<ModelStreamEvent> events)
        {
            if (!_state.Completed)
            {
                foreach (var tool in _state.Tools.Values)
                {
                    if (!tool.Started)
                    {
                        tool.Started = true;
                        events.Add(new ToolCallStartEvent(tool.Index, tool.CallId, tool.Name));
                        var pending = TakePendingArgs(tool);
                        if (pending is not null)
                        {
                            events.Add(new ToolCallArgsDeltaEvent(tool.Index, pending));
                        }
                    }

                    if (!tool.Ended)
                    {
                        tool.Ended = true;
                        events.Add(new ToolCallEndEvent(tool.Index));
                    }
                }

                events.Add(new CompletedEvent(_state.HasToolCall ? "tool_use" : "end_turn"));
            }
        }
    }

    private static string? GetDelta(JsonElement root)
        => ProviderJsonHelpers.TryGetString(root, "delta") ?? ProviderJsonHelpers.TryGetString(root, "text");

    private static int ResolveItemIndex(JsonElement root, JsonElement item, StreamState state)
    {
        var itemId = ProviderJsonHelpers.TryGetString(item, "id");
        if (root.TryGetProperty("output_index", out var outputIndex) && outputIndex.TryGetInt32(out var index))
        {
            if (index >= state.NextIndex)
            {
                state.NextIndex = index + 1;
            }

            if (!string.IsNullOrEmpty(itemId))
            {
                state.ItemToIndex[itemId] = index;
            }

            return index;
        }

        if (!string.IsNullOrEmpty(itemId) && state.ItemToIndex.TryGetValue(itemId, out var mapped))
        {
            return mapped;
        }

        var created = state.NextIndex++;
        if (!string.IsNullOrEmpty(itemId))
        {
            state.ItemToIndex[itemId] = created;
        }

        return created;
    }

    private static int ResolveDeltaIndex(JsonElement root, StreamState state)
    {
        if (root.TryGetProperty("output_index", out var outputIndex) && outputIndex.TryGetInt32(out var index))
        {
            return index;
        }

        var itemId = ProviderJsonHelpers.TryGetString(root, "item_id");
        if (!string.IsNullOrEmpty(itemId))
        {
            if (state.ItemToIndex.TryGetValue(itemId, out var mapped))
            {
                return mapped;
            }

            var created = state.NextIndex++;
            state.ItemToIndex[itemId] = created;
            return created;
        }

        var last = -1;
        foreach (var key in state.Tools.Keys)
        {
            last = key;
        }

        if (last >= 0)
        {
            return last;
        }

        return state.NextIndex++;
    }

    private static ToolCallState GetOrCreateTool(StreamState state, int index)
    {
        if (!state.Tools.TryGetValue(index, out var tool))
        {
            tool = new ToolCallState(index);
            state.Tools.Add(index, tool);
        }

        return tool;
    }

    private static string? TakePendingArgs(ToolCallState tool)
    {
        if (tool.PendingArgs is not { Length: > 0 })
        {
            return null;
        }

        var pending = tool.PendingArgs.ToString();
        tool.PendingArgs.Clear();
        tool.ArgsStreamed = true;
        return pending;
    }

    private static IEnumerable<ModelStreamEvent> CompleteResponse(StreamState state, JsonElement root, bool forceIncomplete)
    {
        var response = root.TryGetProperty("response", out var responseElement) && responseElement.ValueKind == JsonValueKind.Object
            ? responseElement
            : root;
        var status = ProviderJsonHelpers.TryGetString(response, "status");
        var incomplete = forceIncomplete
            || string.Equals(status, "incomplete", StringComparison.OrdinalIgnoreCase)
            || (response.TryGetProperty("incomplete_details", out var incompleteDetails)
                && incompleteDetails.ValueKind == JsonValueKind.Object);

        if (response.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var index = ResolveItemIndex(root, item, state);
                var itemType = ProviderJsonHelpers.TryGetString(item, "type");
                if (itemType == "function_call")
                {
                    state.HasToolCall = true;
                    var tool = GetOrCreateTool(state, index);
                    var itemId = ProviderJsonHelpers.TryGetString(item, "id");
                    var callId = ProviderJsonHelpers.TryGetString(item, "call_id") ?? itemId;
                    if (!string.IsNullOrEmpty(callId))
                    {
                        tool.CallId = callId;
                    }

                    var name = ProviderJsonHelpers.TryGetString(item, "name");
                    if (!string.IsNullOrEmpty(name))
                    {
                        tool.Name = name;
                    }

                    if (!tool.Started)
                    {
                        tool.Started = true;
                        yield return new ToolCallStartEvent(index, tool.CallId, tool.Name);
                    }

                    var pending = TakePendingArgs(tool);
                    if (pending is not null)
                    {
                        yield return new ToolCallArgsDeltaEvent(index, pending);
                    }

                    if (!tool.ArgsStreamed)
                    {
                        var arguments = ProviderJsonHelpers.TryGetString(item, "arguments");
                        if (!string.IsNullOrEmpty(arguments))
                        {
                            tool.ArgsStreamed = true;
                            yield return new ToolCallArgsDeltaEvent(index, arguments);
                        }
                    }

                    if (!tool.Ended)
                    {
                        tool.Ended = true;
                        yield return new ToolCallEndEvent(index);
                    }
                }
                else if (itemType == "reasoning")
                {
                    var itemId = ProviderJsonHelpers.TryGetString(item, "id");
                    if (string.IsNullOrEmpty(itemId) || state.ReasoningItemIds.Add(itemId))
                    {
                        yield return new ThinkingCompletedEvent(null, item.GetRawText());
                    }
                }
            }
        }

        foreach (var tool in state.Tools.Values)
        {
            if (tool.Started && !tool.Ended)
            {
                tool.Ended = true;
                yield return new ToolCallEndEvent(tool.Index);
            }
        }

        if (response.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            var input = ProviderJsonHelpers.TryGetLong(usage, "input_tokens")
                ?? ProviderJsonHelpers.TryGetLong(usage, "prompt_tokens")
                ?? 0;
            var outputTokens = ProviderJsonHelpers.TryGetLong(usage, "output_tokens")
                ?? ProviderJsonHelpers.TryGetLong(usage, "completion_tokens")
                ?? 0;
            long? cached = null;
            if (usage.TryGetProperty("input_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
            {
                cached = ProviderJsonHelpers.TryGetLong(details, "cached_tokens");
            }

            cached ??= ProviderJsonHelpers.TryGetLong(usage, "cached_tokens");
            yield return new UsageEvent(input, outputTokens, cached);
        }

        state.Completed = true;
        var stopReason = incomplete ? "max_tokens" : state.HasToolCall ? "tool_use" : "end_turn";
        yield return new CompletedEvent(stopReason);
    }

    protected override void WriteRequestBody(Utf8JsonWriter writer, ModelRequest request)
    {
        writer.WriteStartObject();
        writer.WriteString("model", ProviderAuth.RawModelId(request));
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            writer.WriteString("instructions", request.SystemPrompt);
        }

        writer.WritePropertyName("input");
        writer.WriteStartArray();
        WriteInput(writer, request.Messages);
        writer.WriteEndArray();

        if (request.Tools is { Count: > 0 })
        {
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            foreach (var tool in request.Tools)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "function");
                writer.WriteString("name", tool.Name);
                writer.WriteString("description", tool.Description ?? string.Empty);
                writer.WritePropertyName("parameters");
                ProviderJsonHelpers.WriteJsonSchema(writer, tool.ParametersJsonSchema);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteBoolean("stream", true);
        if (ResolveMaxTokens(request) is { } maxTokens)
        {
            writer.WriteNumber("max_output_tokens", maxTokens);
        }

        if (TryGetReasoningEffort(request, out var effort))
        {
            writer.WriteStartObject("reasoning");
            writer.WriteString("effort", effort);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteInput(Utf8JsonWriter writer, IReadOnlyList<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            switch (message.Role)
            {
                case ChatRole.System:
                {
                    var text = ProviderJsonHelpers.JoinText(message.Parts);
                    if (!string.IsNullOrEmpty(text))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("role", "system");
                        writer.WritePropertyName("content");
                        writer.WriteStartArray();
                        writer.WriteStartObject();
                        writer.WriteString("type", "input_text");
                        writer.WriteString("text", text);
                        writer.WriteEndObject();
                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    }

                    break;
                }

                case ChatRole.User:
                    WriteUserMessage(writer, message.Parts);
                    break;

                case ChatRole.Assistant:
                    WriteAssistantItems(writer, message.Parts);
                    break;

                case ChatRole.Tool:
                    foreach (var part in message.Parts)
                    {
                        if (part is ToolResultPart result)
                        {
                            WriteFunctionCallOutput(writer, result);
                        }
                    }

                    break;
            }
        }
    }

    private static void WriteUserMessage(Utf8JsonWriter writer, IReadOnlyList<ContentPart> parts)
    {
        var texts = new List<string>();
        var images = new List<ImagePart>();
        foreach (var part in parts)
        {
            switch (part)
            {
                case TextPart text:
                    if (text.Text.Length > 0)
                    {
                        texts.Add(text.Text);
                    }

                    break;
                case ImagePart image:
                    images.Add(image);
                    break;
                case ToolResultPart result:
                    FlushUserContent(writer, texts, images);
                    WriteFunctionCallOutput(writer, result);
                    break;
            }
        }

        FlushUserContent(writer, texts, images);
    }

    private static void FlushUserContent(Utf8JsonWriter writer, List<string> texts, List<ImagePart> images)
    {
        if (texts.Count == 0 && images.Count == 0)
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("role", "user");
        if (images.Count == 0)
        {
            writer.WriteString("content", texts.Count == 1 ? texts[0] : string.Join("\n", texts));
        }
        else
        {
            writer.WritePropertyName("content");
            writer.WriteStartArray();
            foreach (var text in texts)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "input_text");
                writer.WriteString("text", text);
                writer.WriteEndObject();
            }

            foreach (var image in images)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "input_image");
                ProviderJsonHelpers.WriteDataUrlProperty(writer, "image_url", image);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
        texts.Clear();
        images.Clear();
    }

    private static void WriteAssistantItems(Utf8JsonWriter writer, IReadOnlyList<ContentPart> parts)
    {
        var texts = new List<string>();
        foreach (var part in parts)
        {
            switch (part)
            {
                case TextPart text:
                    if (text.Text.Length > 0)
                    {
                        texts.Add(text.Text);
                    }

                    break;
                case ThinkingPart thinking:
                    if (!string.IsNullOrWhiteSpace(thinking.EncryptedData))
                    {
                        FlushAssistantText(writer, texts);
                        ProviderJsonHelpers.TryWriteJsonObject(writer, thinking.EncryptedData);
                    }

                    break;
                case ToolUsePart toolUse:
                    FlushAssistantText(writer, texts);
                    writer.WriteStartObject();
                    writer.WriteString("type", "function_call");
                    writer.WriteString("call_id", toolUse.CallId);
                    writer.WriteString("name", toolUse.Name);
                    writer.WriteString("arguments", toolUse.ArgumentsJson ?? string.Empty);
                    writer.WriteEndObject();
                    break;
                case ToolResultPart result:
                    FlushAssistantText(writer, texts);
                    WriteFunctionCallOutput(writer, result);
                    break;
            }
        }

        FlushAssistantText(writer, texts);
    }

    private static void FlushAssistantText(Utf8JsonWriter writer, List<string> texts)
    {
        if (texts.Count == 0)
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("role", "assistant");
        writer.WritePropertyName("content");
        writer.WriteStartArray();
        foreach (var text in texts)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "output_text");
            writer.WriteString("text", text);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        texts.Clear();
    }

    private static void WriteFunctionCallOutput(Utf8JsonWriter writer, ToolResultPart result)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "function_call_output");
        writer.WriteString("call_id", result.CallId);
        if (result.Images is { Count: > 0 })
        {
            writer.WritePropertyName("output");
            writer.WriteStartArray();
            var text = ToolResultText(result);
            if (text.Length > 0)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "input_text");
                writer.WriteString("text", text);
                writer.WriteEndObject();
            }

            foreach (var image in result.Images)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "input_image");
                ProviderJsonHelpers.WriteDataUrlProperty(writer, "image_url", image);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }
        else
        {
            writer.WriteString("output", ToolResultText(result));
        }

        writer.WriteEndObject();
    }

    private sealed class ToolCallState(int index)
    {
        public int Index { get; } = index;
        public string CallId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder? PendingArgs { get; set; }
        public bool Started { get; set; }
        public bool Ended { get; set; }
        public bool ArgsStreamed { get; set; }
    }

    private sealed class StreamState
    {
        public SortedDictionary<int, ToolCallState> Tools { get; } = new();
        public Dictionary<string, int> ItemToIndex { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ReasoningItemIds { get; } = new(StringComparer.Ordinal);
        public int NextIndex { get; set; }
        public bool HasToolCall { get; set; }
        public bool Completed { get; set; }
    }
}
