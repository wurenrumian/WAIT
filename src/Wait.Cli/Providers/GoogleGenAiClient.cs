using System.Text.Json;

namespace Wait.Cli.Providers;

/// <summary>Google Generative Language (Gemini) streaming client (POST /models/{model}:streamGenerateContent?alt=sse).</summary>
internal sealed class GoogleGenAiClient(HttpClient http, TimeProvider timeProvider) : SseProviderClientBase(http, timeProvider)
{
    protected override string Api => ProviderAuth.GoogleGenAiApi;

    protected override string DefaultBaseUrl => ProviderAuth.DefaultGoogleBaseUrl;

    protected override string BuildEndpoint(ModelRequest request, string baseUrl)
    {
        var rawModel = ProviderAuth.RawModelId(request);
        if (rawModel.StartsWith("models/", StringComparison.Ordinal))
        {
            rawModel = rawModel["models/".Length..];
        }

        var prefix = baseUrl == ProviderAuth.DefaultGoogleBaseUrl
            ? baseUrl + "/v1beta"
            : baseUrl;
        return $"{prefix}/models/{Uri.EscapeDataString(rawModel)}:streamGenerateContent?alt=sse";
    }

    protected override void ApplyAuth(HttpRequestMessage request, HttpContent content, string? apiKey)
    {
        if (apiKey is not null)
        {
            ProviderTransport.SetHeader(request, content, "x-goog-api-key", apiKey);
        }
    }

    protected override IProviderStreamSession CreateSession() => new Session();

    private sealed class Session : IProviderStreamSession
    {
        private int _toolCallCounter;
        private bool _hasToolCall;
        private bool _completed;
        private UsageEvent? _pendingUsage;
        private string? _finishReason;

        public void ProcessSseEvent(SseEvent sse, JsonElement root, List<ModelStreamEvent> events)
        {
            if (root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                throw ProviderErrorParser.CreateStreamError(errorElement);
            }

            string? chunkFinishReason = null;
            if (root.TryGetProperty("candidates", out var candidates)
                && candidates.ValueKind == JsonValueKind.Array
                && candidates.GetArrayLength() > 0
                && candidates[0].ValueKind == JsonValueKind.Object)
            {
                var candidate = candidates[0];
                if (candidate.TryGetProperty("content", out var content)
                    && content.ValueKind == JsonValueKind.Object
                    && content.TryGetProperty("parts", out var parts)
                    && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        if (part.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        if (part.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String)
                        {
                            var text = textElement.GetString();
                            if (!string.IsNullOrEmpty(text))
                            {
                                events.Add(ProviderJsonHelpers.TryGetBool(part, "thought")
                                    ? new ThoughtDeltaEvent(text)
                                    : new TextDeltaEvent(text));
                            }
                        }

                        if (part.TryGetProperty("functionCall", out var functionCall) && functionCall.ValueKind == JsonValueKind.Object)
                        {
                            var name = ProviderJsonHelpers.TryGetString(functionCall, "name") ?? string.Empty;
                            var argumentsJson = GetArgumentsJson(functionCall);
                            var index = _toolCallCounter++;
                            _hasToolCall = true;
                            var callId = $"call_{Guid.NewGuid():N}"[..16];
                            events.Add(new ToolCallStartEvent(index, callId, name));
                            events.Add(new ToolCallArgsDeltaEvent(index, argumentsJson));
                            events.Add(new ToolCallEndEvent(index));
                        }
                    }
                }

                chunkFinishReason = ProviderJsonHelpers.TryGetString(candidate, "finishReason");
            }

            if (!_completed && root.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                var input = ProviderJsonHelpers.TryGetLong(usage, "promptTokenCount") ?? 0;
                var output = ProviderJsonHelpers.TryGetLong(usage, "candidatesTokenCount") ?? 0;
                var cached = ProviderJsonHelpers.TryGetLong(usage, "cachedContentTokenCount");
                _pendingUsage = new UsageEvent(input, output, cached);
            }

            if (!_completed && !string.IsNullOrEmpty(chunkFinishReason))
            {
                _finishReason = chunkFinishReason;
            }

            // Emit usage strictly before completion. If the finish chunk carries no usage yet,
            // wait for the trailing usage chunk (or EOF) before closing the stream.
            if (!_completed && _finishReason is not null && _pendingUsage is not null)
            {
                events.Add(_pendingUsage);
                _pendingUsage = null;
                _completed = true;
                events.Add(new CompletedEvent(MapFinishReason(_finishReason, _hasToolCall)));
            }
        }

        public void Complete(List<ModelStreamEvent> events, bool sawDoneMarker)
        {
            if (_completed)
            {
                return;
            }

            if (_finishReason is null)
            {
                throw new ProviderRequestException(
                    "Google stream ended before finishReason was received",
                    retryable: true);
            }

            if (_pendingUsage is not null)
            {
                events.Add(_pendingUsage);
                _pendingUsage = null;
            }

            _completed = true;
            events.Add(new CompletedEvent(MapFinishReason(_finishReason, _hasToolCall)));
        }
    }

    private static string GetArgumentsJson(JsonElement functionCall)
    {
        if (functionCall.TryGetProperty("args", out var args))
        {
            if (args.ValueKind == JsonValueKind.Object)
            {
                return args.GetRawText();
            }

            if (args.ValueKind == JsonValueKind.String)
            {
                var text = args.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return "{}";
    }

    private static string MapFinishReason(string finishReason, bool hasToolCall)
    {
        if (string.Equals(finishReason, "MAX_TOKENS", StringComparison.OrdinalIgnoreCase))
        {
            return "max_tokens";
        }

        return hasToolCall ? "tool_use" : "end_turn";
    }

    protected override void WriteRequestBody(Utf8JsonWriter writer, ModelRequest request)
    {
        var systemText = BuildSystemText(request, out var callNames);

        writer.WriteStartObject();
        if (!string.IsNullOrEmpty(systemText))
        {
            writer.WriteStartObject("systemInstruction");
            writer.WritePropertyName("parts");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("text", systemText);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WritePropertyName("contents");
        writer.WriteStartArray();
        WriteContents(writer, request.Messages, callNames);
        writer.WriteEndArray();

        if (request.Tools is { Count: > 0 })
        {
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WritePropertyName("functionDeclarations");
            writer.WriteStartArray();
            foreach (var tool in request.Tools)
            {
                writer.WriteStartObject();
                writer.WriteString("name", tool.Name);
                writer.WriteString("description", tool.Description ?? string.Empty);
                writer.WritePropertyName("parameters");
                ProviderJsonHelpers.WriteJsonSchema(writer, tool.ParametersJsonSchema);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
        }

        var maxTokens = ResolveMaxTokens(request);
        var hasEffort = TryGetReasoningEffort(request, out var effort);
        long? thinkingBudget = null;
        if (hasEffort)
        {
            var desired = effort.ToLowerInvariant() switch
            {
                "low" => 1024L,
                "medium" => 4096L,
                "high" => 8192L,
                "max" => 16384L,
                _ => 4096L,
            };
            if (maxTokens is { } cap)
            {
                // Match Anthropic's constraint: thinking budget must stay below max output.
                if (cap > 1024)
                {
                    thinkingBudget = Math.Min(cap - 1, Math.Max(1024L, desired));
                }
            }
            else
            {
                thinkingBudget = desired;
            }
        }

        if (maxTokens is not null || thinkingBudget is not null || request.Temperature is not null)
        {
            writer.WriteStartObject("generationConfig");
            if (maxTokens is { } max)
            {
                writer.WriteNumber("maxOutputTokens", max);
            }

            if (request.Temperature is { } temperature)
            {
                writer.WriteNumber("temperature", temperature);
            }

            if (thinkingBudget is { } budget)
            {
                writer.WriteStartObject("thinkingConfig");
                writer.WriteBoolean("includeThoughts", true);
                writer.WriteNumber("thinkingBudget", budget);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static string? BuildSystemText(
        ModelRequest request,
        out Dictionary<string, string>? callNames)
    {
        List<string>? systemParts = null;
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            systemParts = [request.SystemPrompt];
        }

        callNames = null;
        foreach (var message in request.Messages)
        {
            if (message.Role == ChatRole.System)
            {
                var systemText = ProviderJsonHelpers.JoinText(message.Parts);
                if (!string.IsNullOrEmpty(systemText))
                {
                    systemParts ??= [];
                    systemParts.Add(systemText);
                }

                continue;
            }

            if (message.Role != ChatRole.Assistant)
            {
                continue;
            }

            foreach (var part in message.Parts)
            {
                if (part is ToolUsePart toolUse && !string.IsNullOrEmpty(toolUse.CallId))
                {
                    callNames ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    callNames[toolUse.CallId] = toolUse.Name;
                }
            }
        }

        return systemParts is null ? null : systemParts.Count == 1 ? systemParts[0] : string.Join("\n\n", systemParts);
    }

    /// <summary>
    /// Streams contents directly into the request writer, merging consecutive same-role turns
    /// without materializing intermediate part lists.
    /// </summary>
    private static void WriteContents(
        Utf8JsonWriter writer,
        IReadOnlyList<ChatMessage> messages,
        Dictionary<string, string>? callNames)
    {
        string? openRole = null;
        foreach (var message in messages)
        {
            var role = message.Role switch
            {
                ChatRole.User or ChatRole.Tool => "user",
                ChatRole.Assistant => "model",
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
                writer.WritePropertyName("parts");
                writer.WriteStartArray();
                openRole = role;
            }

            WriteParts(writer, message, callNames);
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
                    case TextPart text when text.Text.Length > 0:
                    case ToolUsePart:
                        return true;
                }
            }
        }

        return false;
    }

    private static void WriteParts(Utf8JsonWriter writer, ChatMessage message, Dictionary<string, string>? callNames)
    {
        if (message.Role is ChatRole.User or ChatRole.Tool)
        {
            var isUser = message.Role == ChatRole.User;
            foreach (var part in message.Parts)
            {
                switch (part)
                {
                    case TextPart text when isUser && text.Text.Length > 0:
                        WriteTextPart(writer, text.Text);
                        break;
                    case ImagePart image when isUser:
                        WriteInlineDataPart(writer, image.MimeType, image.Data);
                        break;
                    case ToolResultPart result:
                    {
                        var name = callNames is not null && callNames.TryGetValue(result.CallId, out var found)
                            ? found
                            : result.CallId;
                        writer.WriteStartObject();
                        writer.WriteStartObject("functionResponse");
                        writer.WriteString("name", name);
                        writer.WriteStartObject("response");
                        writer.WriteString(result.IsError ? "error" : "result", result.Content ?? string.Empty);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                        if (result.Images is { Count: > 0 })
                        {
                            foreach (var image in result.Images)
                            {
                                WriteInlineDataPart(writer, image.MimeType, image.Data);
                            }
                        }

                        break;
                    }
                }
            }

            return;
        }

        foreach (var part in message.Parts)
        {
            switch (part)
            {
                case TextPart text when text.Text.Length > 0:
                    WriteTextPart(writer, text.Text);
                    break;
                case ToolUsePart toolUse:
                    writer.WriteStartObject();
                    writer.WriteStartObject("functionCall");
                    writer.WriteString("name", toolUse.Name);
                    writer.WritePropertyName("args");
                    ProviderJsonHelpers.WriteToolInputObject(writer, toolUse.ArgumentsJson);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    break;
            }
        }
    }

    private static void WriteTextPart(Utf8JsonWriter writer, string text)
    {
        writer.WriteStartObject();
        writer.WriteString("text", text);
        writer.WriteEndObject();
    }

    private static void WriteInlineDataPart(Utf8JsonWriter writer, string mimeType, byte[] data)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("inlineData");
        writer.WriteString("mimeType", mimeType);
        writer.WriteBase64String("data", data);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
