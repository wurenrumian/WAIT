using System.Text;
using System.Text.Json;

namespace Wait.Cli.Providers;

/// <summary>OpenAI Chat Completions streaming client (POST /chat/completions).</summary>
internal sealed class OpenAiCompletionsClient(HttpClient http, TimeProvider timeProvider) : SseProviderClientBase(http, timeProvider)
{
    private static readonly string[] ReasoningFields = ["reasoning_content", "reasoning"];

    protected override string Api => ProviderAuth.OpenAiCompletionsApi;

    protected override string DefaultBaseUrl => ProviderAuth.DefaultOpenAiBaseUrl;

    protected override string BuildEndpoint(ModelRequest request, string baseUrl)
        => baseUrl + "/chat/completions";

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
        private readonly SortedDictionary<int, ToolCallState> _toolStates = new();
        private string? _finishReason;

        public void ProcessSseEvent(SseEvent sse, JsonElement root, List<ModelStreamEvent> events)
        {
            if (root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                throw ProviderErrorParser.CreateStreamError(errorElement);
            }

            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            {
                var choice = choices[0];
                if (choice.ValueKind == JsonValueKind.Object)
                {
                    if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        if (delta.TryGetProperty("content", out var contentElement))
                        {
                            if (contentElement.ValueKind == JsonValueKind.String)
                            {
                                var text = contentElement.GetString();
                                if (!string.IsNullOrEmpty(text))
                                {
                                    events.Add(new TextDeltaEvent(text));
                                }
                            }
                            else if (contentElement.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var part in contentElement.EnumerateArray())
                                {
                                    if (part.ValueKind == JsonValueKind.Object)
                                    {
                                        var text = ProviderJsonHelpers.TryGetString(part, "text");
                                        if (!string.IsNullOrEmpty(text))
                                        {
                                            events.Add(new TextDeltaEvent(text));
                                        }
                                    }
                                }
                            }
                        }

                        foreach (var field in ReasoningFields)
                        {
                            var thought = ProviderJsonHelpers.TryGetString(delta, field);
                            if (!string.IsNullOrEmpty(thought))
                            {
                                events.Add(new ThoughtDeltaEvent(thought));
                            }
                        }

                        if (delta.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                        {
                            var position = 0;
                            foreach (var toolCall in toolCalls.EnumerateArray())
                            {
                                var implicitPosition = position++;
                                if (toolCall.ValueKind != JsonValueKind.Object)
                                {
                                    continue;
                                }

                                var index = ProviderJsonHelpers.TryGetInt(toolCall, "index") ?? implicitPosition;
                                if (!_toolStates.TryGetValue(index, out var state))
                                {
                                    state = new ToolCallState(index);
                                    _toolStates.Add(index, state);
                                }

                                var idDelta = ProviderJsonHelpers.TryGetString(toolCall, "id");
                                if (!string.IsNullOrEmpty(idDelta))
                                {
                                    state.CallId = AppendFragment(state.CallId, idDelta);
                                }

                                if (toolCall.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
                                {
                                    var nameDelta = ProviderJsonHelpers.TryGetString(function, "name");
                                    if (!string.IsNullOrEmpty(nameDelta))
                                    {
                                        state.Name = AppendFragment(state.Name, nameDelta);
                                    }

                                    var argumentsDelta = ProviderJsonHelpers.TryGetString(function, "arguments");
                                    if (state.Started)
                                    {
                                        if (!string.IsNullOrEmpty(argumentsDelta))
                                        {
                                            events.Add(new ToolCallArgsDeltaEvent(index, argumentsDelta));
                                        }
                                    }
                                    else if (!string.IsNullOrEmpty(argumentsDelta))
                                    {
                                        state.PendingArgs ??= new StringBuilder();
                                        state.PendingArgs.Append(argumentsDelta);
                                    }
                                }

                                if (!state.Started && state.Name.Length > 0 && state.PendingArgs is { Length: > 0 })
                                {
                                    state.Started = true;
                                    events.Add(new ToolCallStartEvent(index, state.CallId, state.Name));
                                    var pending = state.PendingArgs.ToString();
                                    state.PendingArgs.Clear();
                                    events.Add(new ToolCallArgsDeltaEvent(index, pending));
                                }
                            }
                        }
                    }

                    var reason = ProviderJsonHelpers.TryGetString(choice, "finish_reason");
                    if (!string.IsNullOrEmpty(reason))
                    {
                        _finishReason = reason;
                    }
                }
            }

            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                events.Add(ReadUsage(usage));
            }
        }

        public void Complete(List<ModelStreamEvent> events, bool sawDoneMarker)
        {
            if (_finishReason is null)
            {
                throw new ProviderRequestException(
                    "OpenAI-compatible stream ended before finish_reason was received",
                    retryable: true);
            }

            foreach (var state in _toolStates.Values)
            {
                if (state.Name.Length == 0)
                {
                    // An incomplete tool call without a name must not become an executable request.
                    continue;
                }

                if (!state.Started)
                {
                    state.Started = true;
                    events.Add(new ToolCallStartEvent(state.Index, state.CallId, state.Name));
                    if (state.PendingArgs is { Length: > 0 })
                    {
                        var pending = state.PendingArgs.ToString();
                        state.PendingArgs.Clear();
                        events.Add(new ToolCallArgsDeltaEvent(state.Index, pending));
                    }
                }

                events.Add(new ToolCallEndEvent(state.Index));
            }

            events.Add(new CompletedEvent(MapFinishReason(_finishReason)));
        }
    }

    private static string MapFinishReason(string finishReason) => finishReason switch
    {
        "tool_calls" or "function_call" => "tool_use",
        "length" or "max_tokens" => "max_tokens",
        _ => "end_turn",
    };

    private static UsageEvent ReadUsage(JsonElement usage)
    {
        var input = ProviderJsonHelpers.TryGetLong(usage, "prompt_tokens")
            ?? ProviderJsonHelpers.TryGetLong(usage, "input_tokens")
            ?? 0;
        var output = ProviderJsonHelpers.TryGetLong(usage, "completion_tokens")
            ?? ProviderJsonHelpers.TryGetLong(usage, "output_tokens")
            ?? 0;

        long? cacheRead = null;
        if (usage.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            cacheRead = ProviderJsonHelpers.TryGetLong(details, "cached_tokens")
                ?? ProviderJsonHelpers.TryGetLong(details, "cache_read_tokens");
        }

        cacheRead ??= ProviderJsonHelpers.TryGetLong(usage, "prompt_cache_hit_tokens")
            ?? ProviderJsonHelpers.TryGetLong(usage, "cache_read_input_tokens");
        var cacheWrite = ProviderJsonHelpers.TryGetLong(usage, "cache_creation_input_tokens")
            ?? ProviderJsonHelpers.TryGetLong(usage, "cache_write_tokens");
        return new UsageEvent(input, output, cacheRead, cacheWrite);
    }

    private static string AppendFragment(string existing, string fragment)
    {
        if (existing.Length == 0)
        {
            return fragment;
        }

        // Some compatible servers resend the complete id/name in a later chunk; ignore only an
        // exact repeat. Never deduplicate a partial suffix: streaming fragments are incremental
        // and may legitimately repeat characters ("she"+"l"+"l", "call_1"+"1").
        if (string.Equals(existing, fragment, StringComparison.Ordinal))
        {
            return existing;
        }

        return existing + fragment;
    }

    protected override void WriteRequestBody(Utf8JsonWriter writer, ModelRequest request)
    {
        writer.WriteStartObject();
        writer.WriteString("model", ProviderAuth.RawModelId(request));

        writer.WritePropertyName("messages");
        writer.WriteStartArray();
        WriteMessages(writer, request);
        writer.WriteEndArray();

        writer.WriteBoolean("stream", true);
        writer.WriteStartObject("stream_options");
        writer.WriteBoolean("include_usage", true);
        writer.WriteEndObject();

        if (request.Tools is { Count: > 0 })
        {
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            foreach (var tool in request.Tools)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "function");
                writer.WriteStartObject("function");
                writer.WriteString("name", tool.Name);
                writer.WriteString("description", tool.Description ?? string.Empty);
                writer.WritePropertyName("parameters");
                ProviderJsonHelpers.WriteJsonSchema(writer, tool.ParametersJsonSchema);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteString("tool_choice", "auto");
        }

        if (ResolveMaxTokens(request) is { } maxTokens)
        {
            writer.WriteNumber("max_tokens", maxTokens);
        }

        if (TryGetReasoningEffort(request, out var effort))
        {
            writer.WriteString("reasoning_effort", effort);
        }

        if (request.Temperature is { } temperature)
        {
            writer.WriteNumber("temperature", temperature);
        }

        writer.WriteEndObject();
    }

    private static void WriteMessages(Utf8JsonWriter writer, ModelRequest request)
    {
        if (!string.IsNullOrEmpty(request.SystemPrompt))
        {
            WriteSimpleMessage(writer, "system", request.SystemPrompt);
        }

        // OpenAI Chat Completions requires every tool result message for an assistant turn to
        // appear contiguously before any follow-up user message. Accumulate tool-result images
        // across consecutive Tool messages and flush them once after the group ends.
        List<ImagePart>? pendingToolImages = null;

        void FlushPendingToolImages()
        {
            if (pendingToolImages is not { Count: > 0 })
            {
                return;
            }

            WriteToolImagesUserMessage(writer, pendingToolImages);
            pendingToolImages = null;
        }

        foreach (var message in request.Messages)
        {
            switch (message.Role)
            {
                case ChatRole.System:
                {
                    FlushPendingToolImages();
                    var text = ProviderJsonHelpers.JoinText(message.Parts);
                    if (!string.IsNullOrEmpty(text))
                    {
                        WriteSimpleMessage(writer, "system", text);
                    }

                    break;
                }

                case ChatRole.User:
                {
                    WriteToolResults(writer, message.Parts, ref pendingToolImages);
                    FlushPendingToolImages();
                    WriteUserContent(writer, message.Parts);
                    break;
                }

                case ChatRole.Assistant:
                    FlushPendingToolImages();
                    WriteAssistantMessage(writer, message.Parts);
                    break;

                case ChatRole.Tool:
                    WriteToolResults(writer, message.Parts, ref pendingToolImages);
                    break;
            }
        }

        FlushPendingToolImages();
    }

    private static void WriteSimpleMessage(Utf8JsonWriter writer, string role, string content)
    {
        writer.WriteStartObject();
        writer.WriteString("role", role);
        writer.WriteString("content", content);
        writer.WriteEndObject();
    }

    private static void WriteToolResults(
        Utf8JsonWriter writer,
        IReadOnlyList<ContentPart> parts,
        ref List<ImagePart>? pendingImages)
    {
        foreach (var part in parts)
        {
            if (part is not ToolResultPart result)
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("role", "tool");
            writer.WriteString("tool_call_id", result.CallId);
            writer.WriteString("content", ToolResultText(result));
            writer.WriteEndObject();

            if (result.Images is { Count: > 0 })
            {
                pendingImages ??= [];
                pendingImages.AddRange(result.Images);
            }
        }
    }

    private static void WriteToolImagesUserMessage(Utf8JsonWriter writer, List<ImagePart> images)
    {
        // Chat Completions tool messages are text-only; follow the full tool-result block with
        // image content in a user message so vision models still see screenshots returned by tools.
        writer.WriteStartObject();
        writer.WriteString("role", "user");
        writer.WritePropertyName("content");
        writer.WriteStartArray();
        foreach (var image in images)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "image_url");
            writer.WriteStartObject("image_url");
            ProviderJsonHelpers.WriteDataUrlProperty(writer, "url", image);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteUserContent(Utf8JsonWriter writer, IReadOnlyList<ContentPart> parts)
    {
        var hasImage = false;
        var hasText = false;
        foreach (var part in parts)
        {
            if (part is ImagePart)
            {
                hasImage = true;
            }
            else if (part is TextPart)
            {
                hasText = true;
            }
        }

        if (!hasImage && !hasText)
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("role", "user");
        if (!hasImage)
        {
            writer.WriteString("content", ProviderJsonHelpers.JoinText(parts) ?? string.Empty);
            writer.WriteEndObject();
            return;
        }

        writer.WritePropertyName("content");
        writer.WriteStartArray();
        foreach (var part in parts)
        {
            switch (part)
            {
                case TextPart text:
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", text.Text);
                    writer.WriteEndObject();
                    break;
                case ImagePart image:
                    writer.WriteStartObject();
                    writer.WriteString("type", "image_url");
                    writer.WriteStartObject("image_url");
                    ProviderJsonHelpers.WriteDataUrlProperty(writer, "url", image);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    break;
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteAssistantMessage(Utf8JsonWriter writer, IReadOnlyList<ContentPart> parts)
    {
        var text = ProviderJsonHelpers.JoinText(parts);
        var thinking = JoinThinking(parts);
        var hasToolUse = false;
        foreach (var part in parts)
        {
            if (part is ToolUsePart)
            {
                hasToolUse = true;
                break;
            }
        }

        if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(thinking) && !hasToolUse)
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("role", "assistant");
        if (string.IsNullOrEmpty(text))
        {
            writer.WriteNull("content");
        }
        else
        {
            writer.WriteString("content", text);
        }

        if (!string.IsNullOrEmpty(thinking))
        {
            writer.WriteString("reasoning_content", thinking);
        }

        if (hasToolUse)
        {
            writer.WritePropertyName("tool_calls");
            writer.WriteStartArray();
            foreach (var part in parts)
            {
                if (part is not ToolUsePart toolUse)
                {
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteString("id", toolUse.CallId);
                writer.WriteString("type", "function");
                writer.WriteStartObject("function");
                writer.WriteString("name", toolUse.Name);
                writer.WriteString("arguments", toolUse.ArgumentsJson ?? string.Empty);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static string? JoinThinking(IReadOnlyList<ContentPart> parts)
    {
        StringBuilder? builder = null;
        foreach (var part in parts)
        {
            if (part is not ThinkingPart thinking || string.IsNullOrEmpty(thinking.Text))
            {
                continue;
            }

            if (builder is null)
            {
                builder = new StringBuilder(thinking.Text);
            }
            else
            {
                builder.Append('\n').Append(thinking.Text);
            }
        }

        return builder?.ToString();
    }

    private sealed class ToolCallState(int index)
    {
        public int Index { get; } = index;
        public string CallId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder? PendingArgs { get; set; }
        public bool Started { get; set; }
    }
}
