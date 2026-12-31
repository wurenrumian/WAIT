using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Wait.Cli.Providers;

/// <summary>Google Generative Language (Gemini) streaming client (POST /models/{model}:streamGenerateContent?alt=sse).</summary>
public sealed class GoogleGenAiClient(HttpClient http) : IModelClient
{
    private readonly HttpClient _http = http ?? throw new ArgumentNullException(nameof(http));

    public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(
        ModelRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var apiKey = ProviderHttp.ResolveApiKey(request, ProviderHttp.GoogleGenAiApi);
        var baseUrl = ProviderHttp.ResolveBaseUrl(request.Provider, ProviderHttp.DefaultGoogleBaseUrl);
        var rawModel = ProviderHttp.RawModelId(request);
        if (rawModel.StartsWith("models/", StringComparison.Ordinal))
        {
            rawModel = rawModel["models/".Length..];
        }

        var prefix = baseUrl == ProviderHttp.DefaultGoogleBaseUrl
            ? baseUrl + "/v1beta"
            : baseUrl;
        var uri = ProviderHttp.ParseUri($"{prefix}/models/{Uri.EscapeDataString(rawModel)}:streamGenerateContent?alt=sse");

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
                    ProviderHttp.SetHeader(req, content, "x-goog-api-key", apiKey);
                }
            },
            ct).ConfigureAwait(false);
        await using var stream = await ProviderHttp.OpenSseStreamAsync(response, ct).ConfigureAwait(false);

        var providerLabel = ProviderHttp.ProviderLabel(request);
        var reader = new SseReader(stream);
        var toolCallCounter = 0;
        var hasToolCall = false;
        var completed = false;
        UsageEvent? pendingUsage = null;
        string? finishReason = null;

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

            if (root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                throw ProviderHttp.CreateStreamError(errorElement);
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
                                yield return ProviderHttp.TryGetBool(part, "thought")
                                    ? new ThoughtDeltaEvent(text)
                                    : new TextDeltaEvent(text);
                            }
                        }

                        if (part.TryGetProperty("functionCall", out var functionCall) && functionCall.ValueKind == JsonValueKind.Object)
                        {
                            var name = ProviderHttp.TryGetString(functionCall, "name") ?? string.Empty;
                            var argumentsJson = GetArgumentsJson(functionCall);
                            var index = toolCallCounter++;
                            hasToolCall = true;
                            var callId = $"call_{Guid.NewGuid():N}"[..16];
                            yield return new ToolCallStartEvent(index, callId, name);
                            yield return new ToolCallArgsDeltaEvent(index, argumentsJson);
                            yield return new ToolCallEndEvent(index);
                        }
                    }
                }

                chunkFinishReason = ProviderHttp.TryGetString(candidate, "finishReason");
            }

            if (!completed && root.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                var input = ProviderHttp.TryGetLong(usage, "promptTokenCount") ?? 0;
                var output = ProviderHttp.TryGetLong(usage, "candidatesTokenCount") ?? 0;
                var cached = ProviderHttp.TryGetLong(usage, "cachedContentTokenCount");
                pendingUsage = new UsageEvent(input, output, cached);
            }

            if (!completed && !string.IsNullOrEmpty(chunkFinishReason))
            {
                finishReason = chunkFinishReason;
            }

            // Emit usage strictly before completion. If the finish chunk carries no usage yet,
            // wait for the trailing usage chunk (or EOF) before closing the stream.
            if (!completed && finishReason is not null && pendingUsage is not null)
            {
                yield return pendingUsage;
                pendingUsage = null;
                completed = true;
                yield return new CompletedEvent(MapFinishReason(finishReason, hasToolCall));
            }
        }

        if (!completed)
        {
            if (pendingUsage is not null)
            {
                yield return pendingUsage;
            }

            yield return new CompletedEvent(finishReason is not null
                ? MapFinishReason(finishReason, hasToolCall)
                : hasToolCall ? "tool_use" : "end_turn");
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

    private static void WriteRequestBody(Utf8JsonWriter writer, ModelRequest request)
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
                ProviderHttp.WriteJsonSchema(writer, tool.ParametersJsonSchema);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
        }

        var maxTokens = ProviderHttp.ResolveMaxTokens(request);
        var hasEffort = ProviderHttp.TryGetReasoningEffort(request, out var effort);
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

        if (maxTokens is not null || thinkingBudget is not null)
        {
            writer.WriteStartObject("generationConfig");
            if (maxTokens is { } max)
            {
                writer.WriteNumber("maxOutputTokens", max);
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
                var systemText = ProviderHttp.JoinText(message.Parts);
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
                    ProviderHttp.WriteToolInputObject(writer, toolUse.ArgumentsJson);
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
