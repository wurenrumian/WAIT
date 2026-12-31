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
            if (string.IsNullOrWhiteSpace(sse.Data))
            {
                continue;
            }

            using var document = ProviderHttp.ParseSseJson(sse.Data, providerLabel);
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
        var (systemText, contents) = BuildContents(request);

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
        foreach (var content in contents)
        {
            WriteContent(writer, content);
        }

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

    private static (string? System, List<GoogleContent> Contents) BuildContents(ModelRequest request)
    {
        var systemParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            systemParts.Add(request.SystemPrompt);
        }

        var callNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in request.Messages)
        {
            if (message.Role != ChatRole.Assistant)
            {
                continue;
            }

            foreach (var part in message.Parts)
            {
                if (part is ToolUsePart toolUse && !string.IsNullOrEmpty(toolUse.CallId))
                {
                    callNames[toolUse.CallId] = toolUse.Name;
                }
            }
        }

        var contents = new List<GoogleContent>();
        foreach (var message in request.Messages)
        {
            switch (message.Role)
            {
                case ChatRole.System:
                {
                    var systemText = ProviderHttp.JoinText(message.Parts);
                    if (!string.IsNullOrEmpty(systemText))
                    {
                        systemParts.Add(systemText);
                    }

                    break;
                }

                case ChatRole.User:
                case ChatRole.Tool:
                {
                    var parts = new List<GooglePart>();
                    foreach (var part in message.Parts)
                    {
                        switch (part)
                        {
                            case TextPart text when message.Role == ChatRole.User && text.Text.Length > 0:
                                parts.Add(new GoogleTextPart(text.Text));
                                break;
                            case ImagePart image when message.Role == ChatRole.User:
                                parts.Add(new GoogleInlineDataPart(image.MimeType, image.Data));
                                break;
                            case ToolResultPart result:
                            {
                                var name = callNames.TryGetValue(result.CallId, out var found) ? found : result.CallId;
                                parts.Add(new GoogleFunctionResponsePart(name, result.Content ?? string.Empty, result.IsError));
                                if (result.Images is { Count: > 0 })
                                {
                                    foreach (var image in result.Images)
                                    {
                                        parts.Add(new GoogleInlineDataPart(image.MimeType, image.Data));
                                    }
                                }

                                break;
                            }
                        }
                    }

                    AddContent(contents, "user", parts);
                    break;
                }

                case ChatRole.Assistant:
                {
                    var parts = new List<GooglePart>();
                    foreach (var part in message.Parts)
                    {
                        switch (part)
                        {
                            case TextPart text when text.Text.Length > 0:
                                parts.Add(new GoogleTextPart(text.Text));
                                break;
                            case ToolUsePart toolUse:
                                parts.Add(new GoogleFunctionCallPart(toolUse.Name, toolUse.ArgumentsJson));
                                break;
                        }
                    }

                    AddContent(contents, "model", parts);
                    break;
                }
            }
        }

        var system = systemParts.Count switch
        {
            0 => null,
            1 => systemParts[0],
            _ => string.Join("\n\n", systemParts),
        };
        return (system, contents);
    }

    private static void AddContent(List<GoogleContent> contents, string role, List<GooglePart> parts)
    {
        if (parts.Count == 0)
        {
            return;
        }

        if (contents.Count > 0 && contents[^1].Role == role)
        {
            contents[^1].Parts.AddRange(parts);
        }
        else
        {
            contents.Add(new GoogleContent(role, parts));
        }
    }

    private static void WriteContent(Utf8JsonWriter writer, GoogleContent content)
    {
        writer.WriteStartObject();
        writer.WriteString("role", content.Role);
        writer.WritePropertyName("parts");
        writer.WriteStartArray();
        foreach (var part in content.Parts)
        {
            writer.WriteStartObject();
            switch (part)
            {
                case GoogleTextPart text:
                    writer.WriteString("text", text.Text);
                    break;

                case GoogleInlineDataPart inline:
                    writer.WriteStartObject("inlineData");
                    writer.WriteString("mimeType", inline.MimeType);
                    writer.WriteString("data", Convert.ToBase64String(inline.Data));
                    writer.WriteEndObject();
                    break;

                case GoogleFunctionCallPart call:
                    writer.WriteStartObject("functionCall");
                    writer.WriteString("name", call.Name);
                    writer.WritePropertyName("args");
                    ProviderHttp.WriteToolInputObject(writer, call.ArgumentsJson);
                    writer.WriteEndObject();
                    break;

                case GoogleFunctionResponsePart response:
                    writer.WriteStartObject("functionResponse");
                    writer.WriteString("name", response.Name);
                    writer.WriteStartObject("response");
                    writer.WriteString(response.IsError ? "error" : "result", response.Content);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    break;
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private abstract record GooglePart;

    private sealed record GoogleTextPart(string Text) : GooglePart;

    private sealed record GoogleInlineDataPart(string MimeType, byte[] Data) : GooglePart;

    private sealed record GoogleFunctionCallPart(string Name, string ArgumentsJson) : GooglePart;

    private sealed record GoogleFunctionResponsePart(string Name, string Content, bool IsError) : GooglePart;

    private sealed record GoogleContent(string Role, List<GooglePart> Parts);
}
