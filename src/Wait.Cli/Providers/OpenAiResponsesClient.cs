using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Wait.Cli.Providers;

/// <summary>OpenAI Responses API streaming client (POST /responses).</summary>
public sealed class OpenAiResponsesClient(HttpClient http) : IModelClient
{
    private readonly HttpClient _http = http ?? throw new ArgumentNullException(nameof(http));

    public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(
        ModelRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var apiKey = ProviderHttp.ResolveApiKey(request, ProviderHttp.OpenAiResponsesApi);
        var baseUrl = ProviderHttp.ResolveBaseUrl(request.Provider, ProviderHttp.DefaultOpenAiBaseUrl);
        var uri = ProviderHttp.ParseUri(baseUrl + "/responses");
        using var response = await ProviderHttp.SendAsync(
            _http,
            request,
            apiKey,
            uri,
            writer => WriteRequestBody(writer, request),
            (req, content) =>
            {
                if (apiKey is not null)
                {
                    ProviderHttp.SetHeader(req, content, "Authorization", "Bearer " + apiKey);
                }
            },
            ct).ConfigureAwait(false);
        await using var stream = await ProviderHttp.OpenSseStreamAsync(response, ct).ConfigureAwait(false);

        var providerLabel = ProviderHttp.ProviderLabel(request);
        var reader = new SseReader(stream);
        var state = new StreamState();

        await foreach (var sse in reader.ReadEventsAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (ProviderHttp.IsNullOrWhiteSpaceUtf8(sse.DataUtf8))
            {
                continue;
            }

            using var document = ProviderHttp.ParseSseJson(sse.DataUtf8, providerLabel);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var eventType = ProviderHttp.TryGetString(root, "type") ?? sse.Event;
            switch (eventType)
            {
                case "response.output_text.delta":
                {
                    var delta = GetDelta(root);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        yield return new TextDeltaEvent(delta);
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
                        yield return new ThoughtDeltaEvent(delta);
                    }

                    break;
                }

                case "response.output_item.added":
                {
                    if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
                    {
                        break;
                    }

                    if (ProviderHttp.TryGetString(item, "type") != "function_call")
                    {
                        break;
                    }

                    var index = ResolveItemIndex(root, item, state);
                    var tool = GetOrCreateTool(state, index);
                    var callId = ProviderHttp.TryGetString(item, "call_id") ?? ProviderHttp.TryGetString(item, "id");
                    if (!string.IsNullOrEmpty(callId))
                    {
                        tool.CallId = callId;
                    }

                    var name = ProviderHttp.TryGetString(item, "name");
                    if (!string.IsNullOrEmpty(name))
                    {
                        tool.Name = name;
                    }

                    state.HasToolCall = true;
                    if (!tool.Started)
                    {
                        tool.Started = true;
                        yield return new ToolCallStartEvent(index, tool.CallId, tool.Name);
                        var pending = TakePendingArgs(tool);
                        if (pending is not null)
                        {
                            yield return new ToolCallArgsDeltaEvent(index, pending);
                        }
                    }

                    break;
                }

                case "response.function_call_arguments.delta":
                {
                    var delta = ProviderHttp.TryGetString(root, "delta") ?? ProviderHttp.TryGetString(root, "arguments");
                    if (string.IsNullOrEmpty(delta))
                    {
                        break;
                    }

                    var index = ResolveDeltaIndex(root, state);
                    var tool = GetOrCreateTool(state, index);
                    state.HasToolCall = true;
                    if (tool.Started)
                    {
                        tool.ArgsStreamed = true;
                        yield return new ToolCallArgsDeltaEvent(index, delta);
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
                    var arguments = ProviderHttp.TryGetString(root, "arguments");
                    if (string.IsNullOrEmpty(arguments))
                    {
                        break;
                    }

                    var index = ResolveDeltaIndex(root, state);
                    var tool = GetOrCreateTool(state, index);
                    state.HasToolCall = true;
                    if (tool.Started)
                    {
                        if (!tool.ArgsStreamed)
                        {
                            tool.ArgsStreamed = true;
                            yield return new ToolCallArgsDeltaEvent(index, arguments);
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

                    var itemType = ProviderHttp.TryGetString(item, "type");
                    if (itemType == "reasoning")
                    {
                        var itemId = ProviderHttp.TryGetString(item, "id");
                        if (!string.IsNullOrEmpty(itemId))
                        {
                            state.ReasoningItemIds.Add(itemId);
                        }

                        yield return new ThinkingCompletedEvent(null, item.GetRawText());
                    }
                    else if (itemType == "function_call")
                    {
                        var index = ResolveItemIndex(root, item, state);
                        var tool = GetOrCreateTool(state, index);
                        state.HasToolCall = true;
                        var callId = ProviderHttp.TryGetString(item, "call_id") ?? ProviderHttp.TryGetString(item, "id");
                        if (!string.IsNullOrEmpty(callId))
                        {
                            tool.CallId = callId;
                        }

                        var name = ProviderHttp.TryGetString(item, "name");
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
                            var arguments = ProviderHttp.TryGetString(item, "arguments");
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

                    break;
                }

                case "response.completed":
                case "response.incomplete":
                {
                    if (state.Completed)
                    {
                        break;
                    }

                    foreach (var completionEvent in Complete(state, root, eventType == "response.incomplete"))
                    {
                        yield return completionEvent;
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
                        throw ProviderHttp.CreateStreamError(error);
                    }

                    var status = ProviderHttp.TryGetString(failure, "status");
                    throw new ProviderRequestException(status is null ? "Provider response failed" : $"Provider response failed ({status})");
                }

                case "error":
                {
                    var error = root.TryGetProperty("error", out var errorObject) && errorObject.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                        ? errorObject
                        : root;
                    throw ProviderHttp.CreateStreamError(error);
                }
            }
        }

        if (!state.Completed)
        {
            foreach (var tool in state.Tools.Values)
            {
                if (!tool.Started)
                {
                    tool.Started = true;
                    yield return new ToolCallStartEvent(tool.Index, tool.CallId, tool.Name);
                    var pending = TakePendingArgs(tool);
                    if (pending is not null)
                    {
                        yield return new ToolCallArgsDeltaEvent(tool.Index, pending);
                    }
                }

                if (!tool.Ended)
                {
                    tool.Ended = true;
                    yield return new ToolCallEndEvent(tool.Index);
                }
            }

            yield return new CompletedEvent(state.HasToolCall ? "tool_use" : "end_turn");
        }
    }

    private static string? GetDelta(JsonElement root)
        => ProviderHttp.TryGetString(root, "delta") ?? ProviderHttp.TryGetString(root, "text");

    private static int ResolveItemIndex(JsonElement root, JsonElement item, StreamState state)
    {
        var itemId = ProviderHttp.TryGetString(item, "id");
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

        var itemId = ProviderHttp.TryGetString(root, "item_id");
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

    private static IEnumerable<ModelStreamEvent> Complete(StreamState state, JsonElement root, bool forceIncomplete)
    {
        var response = root.TryGetProperty("response", out var responseElement) && responseElement.ValueKind == JsonValueKind.Object
            ? responseElement
            : root;
        var status = ProviderHttp.TryGetString(response, "status");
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
                var itemType = ProviderHttp.TryGetString(item, "type");
                if (itemType == "function_call")
                {
                    state.HasToolCall = true;
                    var tool = GetOrCreateTool(state, index);
                    var itemId = ProviderHttp.TryGetString(item, "id");
                    var callId = ProviderHttp.TryGetString(item, "call_id") ?? itemId;
                    if (!string.IsNullOrEmpty(callId))
                    {
                        tool.CallId = callId;
                    }

                    var name = ProviderHttp.TryGetString(item, "name");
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
                        var arguments = ProviderHttp.TryGetString(item, "arguments");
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
                    var itemId = ProviderHttp.TryGetString(item, "id");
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
            var input = ProviderHttp.TryGetLong(usage, "input_tokens")
                ?? ProviderHttp.TryGetLong(usage, "prompt_tokens")
                ?? 0;
            var outputTokens = ProviderHttp.TryGetLong(usage, "output_tokens")
                ?? ProviderHttp.TryGetLong(usage, "completion_tokens")
                ?? 0;
            long? cached = null;
            if (usage.TryGetProperty("input_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
            {
                cached = ProviderHttp.TryGetLong(details, "cached_tokens");
            }

            cached ??= ProviderHttp.TryGetLong(usage, "cached_tokens");
            yield return new UsageEvent(input, outputTokens, cached);
        }

        state.Completed = true;
        var stopReason = incomplete ? "max_tokens" : state.HasToolCall ? "tool_use" : "end_turn";
        yield return new CompletedEvent(stopReason);
    }

    private static void WriteRequestBody(Utf8JsonWriter writer, ModelRequest request)
    {
        writer.WriteStartObject();
        writer.WriteString("model", ProviderHttp.RawModelId(request));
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
                ProviderHttp.WriteJsonSchema(writer, tool.ParametersJsonSchema);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteBoolean("stream", true);
        if (ProviderHttp.ResolveMaxTokens(request) is { } maxTokens)
        {
            writer.WriteNumber("max_output_tokens", maxTokens);
        }

        if (ProviderHttp.TryGetReasoningEffort(request, out var effort))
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
                    var text = ProviderHttp.JoinText(message.Parts);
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
                ProviderHttp.WriteDataUrlProperty(writer, "image_url", image);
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
                        ProviderHttp.TryWriteJsonObject(writer, thinking.EncryptedData);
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
            var text = ProviderHttp.ToolResultText(result);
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
                ProviderHttp.WriteDataUrlProperty(writer, "image_url", image);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }
        else
        {
            writer.WriteString("output", ProviderHttp.ToolResultText(result));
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
