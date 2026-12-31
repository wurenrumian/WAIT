using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Wait.Cli.Providers;

/// <summary>Anthropic Messages API streaming client (POST /messages).</summary>
public sealed class AnthropicMessagesClient(HttpClient http) : IModelClient
{
    private const string AnthropicVersion = "2023-06-01";
    private readonly HttpClient _http = http ?? throw new ArgumentNullException(nameof(http));

    public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(
        ModelRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var apiKey = ProviderHttp.ResolveApiKey(request, ProviderHttp.AnthropicMessagesApi);
        var baseUrl = ProviderHttp.ResolveBaseUrl(request.Provider, ProviderHttp.DefaultAnthropicBaseUrl);
        var endpoint = baseUrl == ProviderHttp.DefaultAnthropicBaseUrl
            ? baseUrl + "/v1/messages"
            : baseUrl + "/messages";
        var uri = ProviderHttp.ParseUri(endpoint);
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
                    ProviderHttp.SetHeader(req, content, "x-api-key", apiKey);
                }

                ProviderHttp.SetHeader(req, content, "anthropic-version", AnthropicVersion);
            },
            ct).ConfigureAwait(false);
        await using var stream = await ProviderHttp.OpenSseStreamAsync(response, ct).ConfigureAwait(false);

        var providerLabel = ProviderHttp.ProviderLabel(request);
        var reader = new SseReader(stream);
        var thinkingSignatures = new Dictionary<int, StringBuilder>();
        var toolBlocks = new HashSet<int>();
        long inputTokens = 0;
        long outputTokens = 0;
        long? cacheRead = null;
        long? cacheWrite = null;
        var hasToolUse = false;
        var completed = false;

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

            var eventType = ProviderHttp.TryGetString(root, "type") ?? sse.Event;
            switch (eventType)
            {
                case "message_start":
                {
                    if (root.TryGetProperty("message", out var startMessage) && startMessage.ValueKind == JsonValueKind.Object
                        && startMessage.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        inputTokens = ProviderHttp.TryGetLong(usage, "input_tokens") ?? inputTokens;
                        outputTokens = ProviderHttp.TryGetLong(usage, "output_tokens") ?? outputTokens;
                        cacheRead = ProviderHttp.TryGetLong(usage, "cache_read_input_tokens") ?? cacheRead;
                        cacheWrite = ProviderHttp.TryGetLong(usage, "cache_creation_input_tokens") ?? cacheWrite;
                    }

                    break;
                }

                case "content_block_start":
                {
                    var index = ProviderHttp.TryGetInt(root, "index") ?? 0;
                    if (!root.TryGetProperty("content_block", out var block) || block.ValueKind != JsonValueKind.Object)
                    {
                        break;
                    }

                    var blockType = ProviderHttp.TryGetString(block, "type");
                    if (blockType == "text")
                    {
                        var text = ProviderHttp.TryGetString(block, "text");
                        if (!string.IsNullOrEmpty(text))
                        {
                            yield return new TextDeltaEvent(text);
                        }
                    }
                    else if (blockType == "thinking")
                    {
                        thinkingSignatures[index] = new StringBuilder();
                        var thinking = ProviderHttp.TryGetString(block, "thinking");
                        if (!string.IsNullOrEmpty(thinking))
                        {
                            yield return new ThoughtDeltaEvent(thinking);
                        }
                    }
                    else if (blockType == "tool_use")
                    {
                        var id = ProviderHttp.TryGetString(block, "id") ?? string.Empty;
                        var name = ProviderHttp.TryGetString(block, "name") ?? string.Empty;
                        hasToolUse = true;
                        toolBlocks.Add(index);
                        yield return new ToolCallStartEvent(index, id, name);
                    }
                    else if (blockType == "redacted_thinking")
                    {
                        yield return new ThinkingCompletedEvent(null, block.GetRawText());
                    }

                    break;
                }

                case "content_block_delta":
                {
                    var index = ProviderHttp.TryGetInt(root, "index") ?? 0;
                    if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                    {
                        break;
                    }

                    switch (ProviderHttp.TryGetString(delta, "type"))
                    {
                        case "text_delta":
                        {
                            var text = ProviderHttp.TryGetString(delta, "text");
                            if (!string.IsNullOrEmpty(text))
                            {
                                yield return new TextDeltaEvent(text);
                            }

                            break;
                        }

                        case "thinking_delta":
                        {
                            var thinking = ProviderHttp.TryGetString(delta, "thinking");
                            if (!string.IsNullOrEmpty(thinking))
                            {
                                yield return new ThoughtDeltaEvent(thinking);
                            }

                            break;
                        }

                        case "signature_delta":
                        {
                            var signature = ProviderHttp.TryGetString(delta, "signature");
                            if (!string.IsNullOrEmpty(signature))
                            {
                                if (!thinkingSignatures.TryGetValue(index, out var signatureBuilder))
                                {
                                    signatureBuilder = new StringBuilder();
                                    thinkingSignatures[index] = signatureBuilder;
                                }

                                signatureBuilder.Append(signature);
                            }

                            break;
                        }

                        case "input_json_delta":
                        {
                            var partialJson = ProviderHttp.TryGetString(delta, "partial_json");
                            if (!string.IsNullOrEmpty(partialJson))
                            {
                                yield return new ToolCallArgsDeltaEvent(index, partialJson);
                            }

                            break;
                        }
                    }

                    break;
                }

                case "content_block_stop":
                {
                    var index = ProviderHttp.TryGetInt(root, "index") ?? 0;
                    if (thinkingSignatures.Remove(index, out var signatureBuilder) && signatureBuilder.Length > 0)
                    {
                        yield return new ThinkingCompletedEvent(signatureBuilder.ToString());
                    }

                    if (toolBlocks.Remove(index))
                    {
                        yield return new ToolCallEndEvent(index);
                    }

                    break;
                }

                case "message_delta":
                {
                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        outputTokens = ProviderHttp.TryGetLong(usage, "output_tokens") ?? outputTokens;
                        inputTokens = ProviderHttp.TryGetLong(usage, "input_tokens") ?? inputTokens;
                        cacheRead = ProviderHttp.TryGetLong(usage, "cache_read_input_tokens") ?? cacheRead;
                        cacheWrite = ProviderHttp.TryGetLong(usage, "cache_creation_input_tokens") ?? cacheWrite;
                    }

                    if (completed)
                    {
                        break;
                    }

                    string? rawStopReason = null;
                    if (root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        rawStopReason = ProviderHttp.TryGetString(delta, "stop_reason");
                    }

                    foreach (var endEvent in CloseToolBlocks(toolBlocks))
                    {
                        yield return endEvent;
                    }

                    yield return new UsageEvent(inputTokens, outputTokens, cacheRead, cacheWrite);
                    yield return new CompletedEvent(rawStopReason is null
                        ? hasToolUse ? "tool_use" : "end_turn"
                        : MapStopReason(rawStopReason));
                    completed = true;
                    break;
                }

                case "message_stop":
                {
                    foreach (var endEvent in CloseToolBlocks(toolBlocks))
                    {
                        yield return endEvent;
                    }

                    if (!completed)
                    {
                        yield return new UsageEvent(inputTokens, outputTokens, cacheRead, cacheWrite);
                        yield return new CompletedEvent(hasToolUse ? "tool_use" : "end_turn");
                        completed = true;
                    }

                    break;
                }

                case "error":
                {
                    var error = root.TryGetProperty("error", out var errorObject)
                        && errorObject.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                        ? errorObject
                        : root;
                    throw ProviderHttp.CreateStreamError(error);
                }
            }
        }

        foreach (var endEvent in CloseToolBlocks(toolBlocks))
        {
            yield return endEvent;
        }

        if (!completed)
        {
            yield return new UsageEvent(inputTokens, outputTokens, cacheRead, cacheWrite);
            yield return new CompletedEvent(hasToolUse ? "tool_use" : "end_turn");
        }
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

    private static void WriteRequestBody(Utf8JsonWriter writer, ModelRequest request)
    {
        var (system, messages) = BuildMessages(request);
        var maxTokens = ResolveMaxTokens(request, out var thinkingBudget);

        writer.WriteStartObject();
        writer.WriteString("model", ProviderHttp.RawModelId(request));
        writer.WriteNumber("max_tokens", maxTokens);

        if (!string.IsNullOrEmpty(system))
        {
            writer.WriteString("system", system);
        }

        writer.WritePropertyName("messages");
        writer.WriteStartArray();
        foreach (var message in messages)
        {
            WriteMessage(writer, message);
        }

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
                ProviderHttp.WriteJsonSchema(writer, tool.ParametersJsonSchema);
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

        writer.WriteEndObject();
    }

    private static long ResolveMaxTokens(ModelRequest request, out long? thinkingBudget)
    {
        var maxTokens = ProviderHttp.ResolveMaxTokens(request) ?? 4096;
        thinkingBudget = null;
        if (!ProviderHttp.TryGetReasoningEffort(request, out var effort))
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

    private static (string? System, List<AnthropicMessage> Messages) BuildMessages(ModelRequest request)
    {
        var systemParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            systemParts.Add(request.SystemPrompt);
        }

        var messages = new List<AnthropicMessage>();
        foreach (var message in request.Messages)
        {
            switch (message.Role)
            {
                case ChatRole.System:
                {
                    var text = ProviderHttp.JoinText(message.Parts);
                    if (!string.IsNullOrEmpty(text))
                    {
                        systemParts.Add(text);
                    }

                    break;
                }

                case ChatRole.User:
                case ChatRole.Tool:
                {
                    var blocks = new List<AnthropicBlock>();
                    foreach (var part in message.Parts)
                    {
                        switch (part)
                        {
                            case TextPart text when message.Role == ChatRole.User && text.Text.Length > 0:
                                blocks.Add(new TextBlock(text.Text));
                                break;
                            case ImagePart image when message.Role == ChatRole.User:
                                blocks.Add(new ImageBlock(image.MimeType, image.Data));
                                break;
                            case ToolResultPart result:
                                blocks.Add(new ToolResultBlock(result.CallId, result.Content ?? string.Empty, result.IsError, result.Images));
                                break;
                        }
                    }

                    AddMessage(messages, "user", blocks);
                    break;
                }

                case ChatRole.Assistant:
                {
                    var blocks = new List<AnthropicBlock>();
                    foreach (var part in message.Parts)
                    {
                        switch (part)
                        {
                            case ThinkingPart thinking when !string.IsNullOrEmpty(thinking.EncryptedData):
                                blocks.Add(new RedactedThinkingBlock(thinking.EncryptedData!));
                                break;
                            case ThinkingPart thinking when !string.IsNullOrEmpty(thinking.Signature):
                                blocks.Add(new ThinkingBlock(thinking.Text ?? string.Empty, thinking.Signature!));
                                break;
                            case TextPart text when text.Text.Length > 0:
                                blocks.Add(new TextBlock(text.Text));
                                break;
                            case ToolUsePart toolUse:
                                blocks.Add(new ToolUseBlock(toolUse.CallId, toolUse.Name, toolUse.ArgumentsJson));
                                break;
                        }
                    }

                    AddMessage(messages, "assistant", blocks);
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
        return (system, messages);
    }

    private static void AddMessage(List<AnthropicMessage> messages, string role, List<AnthropicBlock> blocks)
    {
        if (blocks.Count == 0)
        {
            return;
        }

        if (messages.Count > 0 && messages[^1].Role == role)
        {
            messages[^1].Blocks.AddRange(blocks);
        }
        else
        {
            messages.Add(new AnthropicMessage(role, blocks));
        }
    }

    private static void WriteMessage(Utf8JsonWriter writer, AnthropicMessage message)
    {
        writer.WriteStartObject();
        writer.WriteString("role", message.Role);
        writer.WritePropertyName("content");
        writer.WriteStartArray();
        foreach (var block in message.Blocks)
        {
            switch (block)
            {
                case TextBlock text:
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", text.Text);
                    writer.WriteEndObject();
                    break;

                case ImageBlock image:
                    WriteImageBlock(writer, image.MimeType, image.Data);
                    break;

                case ThinkingBlock thinking:
                    writer.WriteStartObject();
                    writer.WriteString("type", "thinking");
                    writer.WriteString("thinking", thinking.Thinking);
                    writer.WriteString("signature", thinking.Signature);
                    writer.WriteEndObject();
                    break;

                case RedactedThinkingBlock redacted:
                    WriteRedactedThinking(writer, redacted.EncryptedData);
                    break;

                case ToolUseBlock toolUse:
                    writer.WriteStartObject();
                    writer.WriteString("type", "tool_use");
                    writer.WriteString("id", toolUse.Id);
                    writer.WriteString("name", toolUse.Name);
                    writer.WritePropertyName("input");
                    ProviderHttp.WriteToolInputObject(writer, toolUse.ArgumentsJson);
                    writer.WriteEndObject();
                    break;

                case ToolResultBlock result:
                    writer.WriteStartObject();
                    writer.WriteString("type", "tool_result");
                    writer.WriteString("tool_use_id", result.ToolUseId);
                    if (result.Images is { Count: > 0 })
                    {
                        writer.WritePropertyName("content");
                        writer.WriteStartArray();
                        if (!string.IsNullOrEmpty(result.Content))
                        {
                            writer.WriteStartObject();
                            writer.WriteString("type", "text");
                            writer.WriteString("text", result.Content);
                            writer.WriteEndObject();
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
                    break;
            }
        }

        writer.WriteEndArray();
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
        writer.WriteString("data", Convert.ToBase64String(data));
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private abstract record AnthropicBlock;

    private sealed record TextBlock(string Text) : AnthropicBlock;

    private sealed record ImageBlock(string MimeType, byte[] Data) : AnthropicBlock;

    private sealed record ThinkingBlock(string Thinking, string Signature) : AnthropicBlock;

    private sealed record RedactedThinkingBlock(string EncryptedData) : AnthropicBlock;

    private sealed record ToolUseBlock(string Id, string Name, string ArgumentsJson) : AnthropicBlock;

    private sealed record ToolResultBlock(string ToolUseId, string Content, bool IsError, IReadOnlyList<ImagePart>? Images) : AnthropicBlock;

    private sealed record AnthropicMessage(string Role, List<AnthropicBlock> Blocks);
}
