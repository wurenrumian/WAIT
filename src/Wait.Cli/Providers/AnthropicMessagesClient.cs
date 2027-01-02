using System.Text;
using System.Text.Json;

namespace Wait.Cli.Providers;

/// <summary>Anthropic Messages API streaming client (POST /messages).</summary>
internal sealed class AnthropicMessagesClient(HttpClient http, TimeProvider timeProvider) : SseProviderClientBase(http, timeProvider)
{
    private const string AnthropicVersion = "2023-06-01";

    protected override string Api => ProviderAuth.AnthropicMessagesApi;

    protected override string DefaultBaseUrl => ProviderAuth.DefaultAnthropicBaseUrl;

    protected override string BuildEndpoint(ModelRequest request, string baseUrl)
        => baseUrl == ProviderAuth.DefaultAnthropicBaseUrl
            ? baseUrl + "/v1/messages"
            : baseUrl + "/messages";

    protected override void ApplyAuth(HttpRequestMessage request, HttpContent content, string? apiKey)
    {
        if (apiKey is not null)
        {
            ProviderTransport.SetHeader(request, content, "x-api-key", apiKey);
        }

        ProviderTransport.SetHeader(request, content, "anthropic-version", AnthropicVersion);
    }

    protected override IProviderStreamSession CreateSession() => new Session();

    private sealed class Session : IProviderStreamSession
    {
        private readonly Dictionary<int, StringBuilder> _thinkingSignatures = new();
        private readonly HashSet<int> _toolBlocks = new();
        private long _inputTokens;
        private long _outputTokens;
        private long? _cacheRead;
        private long? _cacheWrite;
        private bool _hasToolUse;
        private bool _completed;

        public void ProcessSseEvent(SseEvent sse, JsonElement root, List<ModelStreamEvent> events)
        {
            var eventType = ProviderJsonHelpers.TryGetString(root, "type") ?? sse.Event;
            switch (eventType)
            {
                case "message_start":
                {
                    if (root.TryGetProperty("message", out var startMessage) && startMessage.ValueKind == JsonValueKind.Object
                        && startMessage.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        _inputTokens = ProviderJsonHelpers.TryGetLong(usage, "input_tokens") ?? _inputTokens;
                        _outputTokens = ProviderJsonHelpers.TryGetLong(usage, "output_tokens") ?? _outputTokens;
                        _cacheRead = ProviderJsonHelpers.TryGetLong(usage, "cache_read_input_tokens") ?? _cacheRead;
                        _cacheWrite = ProviderJsonHelpers.TryGetLong(usage, "cache_creation_input_tokens") ?? _cacheWrite;
                    }

                    break;
                }

                case "content_block_start":
                {
                    var index = ProviderJsonHelpers.TryGetInt(root, "index") ?? 0;
                    if (!root.TryGetProperty("content_block", out var block) || block.ValueKind != JsonValueKind.Object)
                    {
                        break;
                    }

                    var blockType = ProviderJsonHelpers.TryGetString(block, "type");
                    if (blockType == "text")
                    {
                        var text = ProviderJsonHelpers.TryGetString(block, "text");
                        if (!string.IsNullOrEmpty(text))
                        {
                            events.Add(new TextDeltaEvent(text));
                        }
                    }
                    else if (blockType == "thinking")
                    {
                        _thinkingSignatures[index] = new StringBuilder();
                        var thinking = ProviderJsonHelpers.TryGetString(block, "thinking");
                        if (!string.IsNullOrEmpty(thinking))
                        {
                            events.Add(new ThoughtDeltaEvent(thinking));
                        }
                    }
                    else if (blockType == "tool_use")
                    {
                        var id = ProviderJsonHelpers.TryGetString(block, "id") ?? string.Empty;
                        var name = ProviderJsonHelpers.TryGetString(block, "name") ?? string.Empty;
                        _hasToolUse = true;
                        _toolBlocks.Add(index);
                        events.Add(new ToolCallStartEvent(index, id, name));
                    }
                    else if (blockType == "redacted_thinking")
                    {
                        events.Add(new ThinkingCompletedEvent(null, block.GetRawText()));
                    }

                    break;
                }

                case "content_block_delta":
                {
                    var index = ProviderJsonHelpers.TryGetInt(root, "index") ?? 0;
                    if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                    {
                        break;
                    }

                    switch (ProviderJsonHelpers.TryGetString(delta, "type"))
                    {
                        case "text_delta":
                        {
                            var text = ProviderJsonHelpers.TryGetString(delta, "text");
                            if (!string.IsNullOrEmpty(text))
                            {
                                events.Add(new TextDeltaEvent(text));
                            }

                            break;
                        }

                        case "thinking_delta":
                        {
                            var thinking = ProviderJsonHelpers.TryGetString(delta, "thinking");
                            if (!string.IsNullOrEmpty(thinking))
                            {
                                events.Add(new ThoughtDeltaEvent(thinking));
                            }

                            break;
                        }

                        case "signature_delta":
                        {
                            var signature = ProviderJsonHelpers.TryGetString(delta, "signature");
                            if (!string.IsNullOrEmpty(signature))
                            {
                                if (!_thinkingSignatures.TryGetValue(index, out var signatureBuilder))
                                {
                                    signatureBuilder = new StringBuilder();
                                    _thinkingSignatures[index] = signatureBuilder;
                                }

                                signatureBuilder.Append(signature);
                            }

                            break;
                        }

                        case "input_json_delta":
                        {
                            var partialJson = ProviderJsonHelpers.TryGetString(delta, "partial_json");
                            if (!string.IsNullOrEmpty(partialJson))
                            {
                                events.Add(new ToolCallArgsDeltaEvent(index, partialJson));
                            }

                            break;
                        }
                    }

                    break;
                }

                case "content_block_stop":
                {
                    var index = ProviderJsonHelpers.TryGetInt(root, "index") ?? 0;
                    if (_thinkingSignatures.Remove(index, out var signatureBuilder) && signatureBuilder.Length > 0)
                    {
                        events.Add(new ThinkingCompletedEvent(signatureBuilder.ToString()));
                    }

                    if (_toolBlocks.Remove(index))
                    {
                        events.Add(new ToolCallEndEvent(index));
                    }

                    break;
                }

                case "message_delta":
                {
                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        _outputTokens = ProviderJsonHelpers.TryGetLong(usage, "output_tokens") ?? _outputTokens;
                        _inputTokens = ProviderJsonHelpers.TryGetLong(usage, "input_tokens") ?? _inputTokens;
                        _cacheRead = ProviderJsonHelpers.TryGetLong(usage, "cache_read_input_tokens") ?? _cacheRead;
                        _cacheWrite = ProviderJsonHelpers.TryGetLong(usage, "cache_creation_input_tokens") ?? _cacheWrite;
                    }

                    if (_completed)
                    {
                        break;
                    }

                    string? rawStopReason = null;
                    if (root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        rawStopReason = ProviderJsonHelpers.TryGetString(delta, "stop_reason");
                    }

                    foreach (var endEvent in CloseToolBlocks(_toolBlocks))
                    {
                        events.Add(endEvent);
                    }

                    events.Add(BuildUsageEvent());
                    events.Add(new CompletedEvent(rawStopReason is null
                        ? _hasToolUse ? "tool_use" : "end_turn"
                        : MapStopReason(rawStopReason)));
                    _completed = true;
                    break;
                }

                case "message_stop":
                {
                    foreach (var endEvent in CloseToolBlocks(_toolBlocks))
                    {
                        events.Add(endEvent);
                    }

                    if (!_completed)
                    {
                        events.Add(BuildUsageEvent());
                        events.Add(new CompletedEvent(_hasToolUse ? "tool_use" : "end_turn"));
                        _completed = true;
                    }

                    break;
                }

                case "error":
                {
                    var error = root.TryGetProperty("error", out var errorObject)
                        && errorObject.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                        ? errorObject
                        : root;
                    throw ProviderErrorParser.CreateStreamError(error);
                }
            }
        }

        public void Complete(List<ModelStreamEvent> events, bool sawDoneMarker)
        {
            if (!_completed)
            {
                throw new ProviderRequestException(
                    "Anthropic stream ended before message_stop or a stop_reason was received",
                    retryable: true);
            }
        }

        /// <summary>
        /// Anthropic reports non-cached input separately from cache read/write tokens; normalize
        /// InputTokens to the total input while keeping cache values as a breakdown.
        /// </summary>
        private UsageEvent BuildUsageEvent() => new(
            _inputTokens + (_cacheRead ?? 0) + (_cacheWrite ?? 0),
            _outputTokens,
            _cacheRead,
            _cacheWrite);
    }

    private static List<ModelStreamEvent> CloseToolBlocks(HashSet<int> toolBlocks)
    {
        if (toolBlocks.Count == 0)
        {
            return [];
        }

        var indexes = new int[toolBlocks.Count];
        toolBlocks.CopyTo(indexes);
        Array.Sort(indexes);
        toolBlocks.Clear();
        var events = new List<ModelStreamEvent>(indexes.Length);
        foreach (var index in indexes)
        {
            events.Add(new ToolCallEndEvent(index));
        }

        return events;
    }

    private static string MapStopReason(string stopReason) => stopReason switch
    {
        "tool_use" => "tool_use",
        "max_tokens" => "max_tokens",
        _ => "end_turn",
    };

    protected override void WriteRequestBody(Utf8JsonWriter writer, ModelRequest request)
    {
        var system = BuildSystemText(request);
        var maxTokens = ResolveMaxTokensWithThinking(request, out var thinkingBudget);

        writer.WriteStartObject();
        writer.WriteString("model", ProviderAuth.RawModelId(request));
        writer.WriteNumber("max_tokens", maxTokens);

        if (!string.IsNullOrEmpty(system))
        {
            writer.WriteString("system", system);
        }

        writer.WritePropertyName("messages");
        writer.WriteStartArray();
        WriteMessages(writer, request.Messages);
        writer.WriteEndArray();

        if (request.Tools is { Count: > 0 })
        {
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            foreach (var tool in request.Tools)
            {
                writer.WriteStartObject();
                writer.WriteString("name", tool.Name);
                writer.WriteString("description", tool.Description ?? string.Empty);
                writer.WritePropertyName("input_schema");
                ProviderJsonHelpers.WriteJsonSchema(writer, tool.ParametersJsonSchema);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteBoolean("stream", true);
        if (thinkingBudget is { } budget)
        {
            writer.WriteStartObject("thinking");
            writer.WriteString("type", "enabled");
            writer.WriteNumber("budget_tokens", budget);
            writer.WriteEndObject();
        }

        // Extended thinking requires temperature 1; only send the configured value without thinking.
        if (thinkingBudget is null && request.Temperature is { } temperature)
        {
            writer.WriteNumber("temperature", temperature);
        }

        writer.WriteEndObject();
    }

    private static string? BuildSystemText(ModelRequest request)
    {
        List<string>? parts = null;
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            parts = [request.SystemPrompt];
        }

        foreach (var message in request.Messages)
        {
            if (message.Role != ChatRole.System)
            {
                continue;
            }

            var text = ProviderJsonHelpers.JoinText(message.Parts);
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            parts ??= [];
            parts.Add(text);
        }

        return parts is null ? null : parts.Count == 1 ? parts[0] : string.Join("\n\n", parts);
    }

    private static long ResolveMaxTokensWithThinking(ModelRequest request, out long? thinkingBudget)
    {
        var maxTokens = ResolveMaxTokens(request) ?? 4096;
        thinkingBudget = null;
        if (!TryGetReasoningEffort(request, out var effort))
        {
            return maxTokens;
        }

        var desired = effort.ToLowerInvariant() switch
        {
            "low" => 2048L,
            "medium" => 4096L,
            "high" => 8192L,
            "max" => 16384L,
            _ => 4096L,
        };
        // Anthropic thinking requires budget_tokens >= 1024 and < max_tokens. When the
        // fitted output cap is at the floor (1024), drop thinking rather than inflate
        // max_tokens past the window budget.
        if (maxTokens <= 1024)
        {
            return maxTokens;
        }

        thinkingBudget = Math.Min(maxTokens - 1, Math.Max(1024L, desired));
        return maxTokens;
    }

    /// <summary>
    /// Streams the message array directly into the request writer, merging consecutive same-role
    /// turns without materializing intermediate block lists.
    /// </summary>
    private static void WriteMessages(Utf8JsonWriter writer, IReadOnlyList<ChatMessage> messages)
    {
        string? openRole = null;
        foreach (var message in messages)
        {
            var role = message.Role switch
            {
                ChatRole.User or ChatRole.Tool => "user",
                ChatRole.Assistant => "assistant",
                _ => null,
            };
            if (role is null || !HasContent(message))
            {
                continue;
            }

            if (!string.Equals(openRole, role, StringComparison.Ordinal))
            {
                if (openRole is not null)
                {
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                writer.WriteStartObject();
                writer.WriteString("role", role);
                writer.WritePropertyName("content");
                writer.WriteStartArray();
                openRole = role;
            }

            WriteBlocks(writer, message);
        }

        if (openRole is not null)
        {
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
    }

    private static bool HasContent(ChatMessage message)
    {
        var isUser = message.Role == ChatRole.User;
        if (message.Role is ChatRole.User or ChatRole.Tool)
        {
            foreach (var part in message.Parts)
            {
                switch (part)
                {
                    case TextPart text when isUser && text.Text.Length > 0:
                    case ImagePart when isUser:
                    case ToolResultPart:
                        return true;
                }
            }

            return false;
        }

        if (message.Role == ChatRole.Assistant)
        {
            foreach (var part in message.Parts)
            {
                switch (part)
                {
                    case ThinkingPart encrypted when !string.IsNullOrEmpty(encrypted.EncryptedData):
                    case ThinkingPart signed when !string.IsNullOrEmpty(signed.Signature):
                    case TextPart text when text.Text.Length > 0:
                    case ToolUsePart:
                        return true;
                }
            }
        }

        return false;
    }

    private static void WriteBlocks(Utf8JsonWriter writer, ChatMessage message)
    {
        if (message.Role is ChatRole.User or ChatRole.Tool)
        {
            var isUser = message.Role == ChatRole.User;
            foreach (var part in message.Parts)
            {
                switch (part)
                {
                    case TextPart text when isUser && text.Text.Length > 0:
                        WriteTextBlock(writer, text.Text);
                        break;
                    case ImagePart image when isUser:
                        WriteImageBlock(writer, image.MimeType, image.Data);
                        break;
                    case ToolResultPart result:
                        WriteToolResultBlock(writer, result);
                        break;
                }
            }

            return;
        }

        foreach (var part in message.Parts)
        {
            switch (part)
            {
                case ThinkingPart encrypted when !string.IsNullOrEmpty(encrypted.EncryptedData):
                    WriteRedactedThinking(writer, encrypted.EncryptedData!);
                    break;
                case ThinkingPart signed when !string.IsNullOrEmpty(signed.Signature):
                    writer.WriteStartObject();
                    writer.WriteString("type", "thinking");
                    writer.WriteString("thinking", signed.Text ?? string.Empty);
                    writer.WriteString("signature", signed.Signature);
                    writer.WriteEndObject();
                    break;
                case TextPart text when text.Text.Length > 0:
                    WriteTextBlock(writer, text.Text);
                    break;
                case ToolUsePart toolUse:
                    writer.WriteStartObject();
                    writer.WriteString("type", "tool_use");
                    writer.WriteString("id", toolUse.CallId);
                    writer.WriteString("name", toolUse.Name);
                    writer.WritePropertyName("input");
                    ProviderJsonHelpers.WriteToolInputObject(writer, toolUse.ArgumentsJson);
                    writer.WriteEndObject();
                    break;
            }
        }
    }

    private static void WriteTextBlock(Utf8JsonWriter writer, string text)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "text");
        writer.WriteString("text", text);
        writer.WriteEndObject();
    }

    private static void WriteToolResultBlock(Utf8JsonWriter writer, ToolResultPart result)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "tool_result");
        writer.WriteString("tool_use_id", result.CallId);
        if (result.Images is { Count: > 0 })
        {
            writer.WritePropertyName("content");
            writer.WriteStartArray();
            if (!string.IsNullOrEmpty(result.Content))
            {
                WriteTextBlock(writer, result.Content);
            }

            foreach (var image in result.Images)
            {
                WriteImageBlock(writer, image.MimeType, image.Data);
            }

            writer.WriteEndArray();
        }
        else
        {
            writer.WriteString("content", result.Content);
        }

        if (result.IsError)
        {
            writer.WriteBoolean("is_error", true);
        }

        writer.WriteEndObject();
    }

    private static void WriteRedactedThinking(Utf8JsonWriter writer, string encryptedData)
    {
        try
        {
            using var document = JsonDocument.Parse(encryptedData);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var root = document.RootElement;
                if (root.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String
                    && type.GetString() == "redacted_thinking"
                    && root.TryGetProperty("data", out var data)
                    && data.ValueKind == JsonValueKind.String)
                {
                    root.WriteTo(writer);
                    return;
                }

                if (root.TryGetProperty("data", out var dataOnly) && dataOnly.ValueKind == JsonValueKind.String)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "redacted_thinking");
                    writer.WriteString("data", dataOnly.GetString());
                    writer.WriteEndObject();
                    return;
                }
            }
        }
        catch (JsonException)
        {
        }

        writer.WriteStartObject();
        writer.WriteString("type", "redacted_thinking");
        writer.WriteString("data", encryptedData);
        writer.WriteEndObject();
    }

    private static void WriteImageBlock(Utf8JsonWriter writer, string mimeType, byte[] data)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "image");
        writer.WriteStartObject("source");
        writer.WriteString("type", "base64");
        writer.WriteString("media_type", mimeType);
        writer.WriteBase64String("data", data);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
