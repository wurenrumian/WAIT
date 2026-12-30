using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;

namespace Wait.Cli.Providers;

/// <summary>Shared HTTP/auth/JSON/error helpers for provider clients.</summary>
internal static class ProviderHttp
{
    public const string OpenAiCompletionsApi = "openai-completions";
    public const string OpenAiResponsesApi = "openai-responses";
    public const string AnthropicMessagesApi = "anthropic-messages";
    public const string GoogleGenAiApi = "google-generative-ai";

    public const string DefaultOpenAiBaseUrl = "https://api.openai.com/v1";
    public const string DefaultAnthropicBaseUrl = "https://api.anthropic.com";
    public const string DefaultGoogleBaseUrl = "https://generativelanguage.googleapis.com";

    public static string ResolveApi(ModelRequest request)
    {
        var api = !string.IsNullOrWhiteSpace(request.Provider.Api)
            ? request.Provider.Api
            : request.Model.Api;
        return api?.Trim() ?? string.Empty;
    }

    /// <summary>Model id as sent upstream: strips a leading "&lt;provider&gt;/" prefix when present.</summary>
    public static string RawModelId(ModelRequest request)
    {
        var id = request.Model.Id;
        var providerName = !string.IsNullOrWhiteSpace(request.Provider.Name)
            ? request.Provider.Name
            : request.Model.Provider;
        if (!string.IsNullOrEmpty(providerName))
        {
            var prefix = providerName + "/";
            if (id.StartsWith(prefix, StringComparison.Ordinal))
            {
                return id[prefix.Length..];
            }
        }

        return id;
    }

    public static string ResolveBaseUrl(ResolvedProvider provider, string defaultBaseUrl)
    {
        var baseUrl = string.IsNullOrWhiteSpace(provider.BaseUrl)
            ? defaultBaseUrl
            : provider.BaseUrl.Trim();
        return baseUrl.TrimEnd('/');
    }

    public static long? ResolveMaxTokens(ModelRequest request)
    {
        var value = request.MaxOutputTokens ?? request.Model.MaxOutput;
        return value > 0 ? value : null;
    }

    public static bool TryGetReasoningEffort(ModelRequest request, out string effort)
    {
        effort = request.Effort?.Trim() ?? string.Empty;
        return effort.Length > 0
            && !effort.Equals("none", StringComparison.OrdinalIgnoreCase)
            && !effort.Equals("off", StringComparison.OrdinalIgnoreCase);
    }

    public static string ProviderLabel(ModelRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Provider.Name))
        {
            return request.Provider.Name;
        }

        if (!string.IsNullOrWhiteSpace(request.Model.Provider))
        {
            return request.Model.Provider;
        }

        return "provider";
    }

    /// <summary>
    /// Resolves the API key for the request. Returns null when auth is disabled ("none").
    /// Throws <see cref="MissingApiKeyException"/> when no key is configured or present in the environment.
    /// </summary>
    public static string? ResolveApiKey(ModelRequest request, string api)
    {
        var provider = request.Provider;
        if (string.Equals(provider.Auth?.Trim(), "none", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(provider.ApiKey))
        {
            return provider.ApiKey.Trim();
        }

        if (!string.IsNullOrWhiteSpace(provider.ApiKeyEnv))
        {
            var envName = provider.ApiKeyEnv.Trim();
            var value = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }

            throw new MissingApiKeyException(provider.Name, envName);
        }

        if (api == GoogleGenAiApi)
        {
            var gemini = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            if (!string.IsNullOrWhiteSpace(gemini))
            {
                return gemini.Trim();
            }

            var google = Environment.GetEnvironmentVariable("GOOGLE_API_KEY");
            if (!string.IsNullOrWhiteSpace(google))
            {
                return google.Trim();
            }

            throw new MissingApiKeyException(provider.Name, "GEMINI_API_KEY");
        }

        var defaultEnv = DefaultApiKeyEnv(api, provider.Name);
        var envValue = Environment.GetEnvironmentVariable(defaultEnv);
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            return envValue.Trim();
        }

        throw new MissingApiKeyException(provider.Name, defaultEnv);
    }

    public static string DefaultApiKeyEnv(string api, string providerName)
    {
        switch (api)
        {
            case OpenAiCompletionsApi:
            case OpenAiResponsesApi:
                return "OPENAI_API_KEY";
            case AnthropicMessagesApi:
                return "ANTHROPIC_API_KEY";
            case GoogleGenAiApi:
                return "GEMINI_API_KEY";
            default:
                if (api.StartsWith("openai-", StringComparison.OrdinalIgnoreCase))
                {
                    return "OPENAI_API_KEY";
                }

                var name = string.IsNullOrWhiteSpace(providerName) ? "PROVIDER" : providerName;
                return name.ToUpperInvariant().Replace('-', '_') + "_API_KEY";
        }
    }

    public static HttpContent CreateJsonContent(Action<Utf8JsonWriter> writeBody)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writeBody(writer);
        }

        var content = new ReadOnlyMemoryContent(buffer.WrittenMemory);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    public static HttpRequestMessage CreateRequest(
        ModelRequest request,
        Uri uri,
        Action<Utf8JsonWriter> writeBody,
        Action<HttpRequestMessage, HttpContent>? applyAuth = null)
    {
        var content = CreateJsonContent(writeBody);
        var message = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
        applyAuth?.Invoke(message, content);

        var provider = request.Provider;
        if (!string.IsNullOrWhiteSpace(provider.PromptCacheSessionHeader) && !string.IsNullOrEmpty(request.SessionId))
        {
            SetHeader(message, content, provider.PromptCacheSessionHeader, request.SessionId);
        }

        if (provider.Headers is not null)
        {
            foreach (var header in provider.Headers)
            {
                if (!string.IsNullOrEmpty(header.Key))
                {
                    SetHeader(message, content, header.Key, header.Value);
                }
            }
        }

        return message;
    }

    public static void SetHeader(HttpRequestMessage request, HttpContent content, string name, string value)
    {
        request.Headers.Remove(name);
        if (request.Headers.TryAddWithoutValidation(name, value))
        {
            return;
        }

        content.Headers.Remove(name);
        content.Headers.TryAddWithoutValidation(name, value);
    }

    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new ProviderRequestException("Provider request timed out", retryable: true, inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderRequestException($"Provider request failed: {ex.Message}", retryable: true, inner: ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                string body;
                try
                {
                    body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    body = string.Empty;
                }

                throw CreateHttpError(response, body);
            }
        }

        return response;
    }

    public static ProviderRequestException CreateHttpError(HttpResponseMessage response, string body)
    {
        var status = (int)response.StatusCode;
        var message = ExtractErrorMessage(body) ?? response.ReasonPhrase ?? "Request failed";
        var code = ExtractErrorCode(body);
        return new ProviderRequestException(
            $"HTTP {status}: {message}",
            statusCode: status,
            errorCode: code,
            retryable: IsRetryableStatus(status),
            retryAfterMs: ParseRetryAfter(response.Headers),
            isAuthenticationFailure: status == 401 || status == 403);
    }

    public static bool IsRetryableStatus(int status)
        => status is 408 or 409 or 429 || status >= 500;

    public static int? ParseRetryAfter(HttpResponseHeaders headers)
    {
        if (headers.TryGetValues("retry-after-ms", out var msValues))
        {
            foreach (var raw in msValues)
            {
                if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && ms >= 0)
                {
                    return (int)Math.Min(int.MaxValue, Math.Round(ms, MidpointRounding.AwayFromZero));
                }
            }
        }

        var retryAfter = headers.RetryAfter;
        if (retryAfter is not null)
        {
            if (retryAfter.Delta is { } delta)
            {
                return (int)Math.Min(int.MaxValue, Math.Max(0, Math.Round(delta.TotalMilliseconds, MidpointRounding.AwayFromZero)));
            }

            if (retryAfter.Date is { } date)
            {
                var remaining = (date - DateTimeOffset.UtcNow).TotalMilliseconds;
                return (int)Math.Min(int.MaxValue, Math.Max(0, Math.Round(remaining, MidpointRounding.AwayFromZero)));
            }
        }

        if (headers.TryGetValues("Retry-After", out var secondValues))
        {
            foreach (var raw in secondValues)
            {
                if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
                {
                    return (int)Math.Min(int.MaxValue, Math.Round(seconds * 1000, MidpointRounding.AwayFromZero));
                }
            }
        }

        return null;
    }

    public static string? ExtractErrorMessage(string? body)
    {
        var envelope = TryParseErrorEnvelope(body);
        if (envelope is not null)
        {
            var message = envelope.Error?.Message ?? envelope.Message;
            if (!string.IsNullOrWhiteSpace(message))
            {
                return message;
            }
        }

        var trimmed = body?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return trimmed.Length <= 300 ? trimmed : trimmed[..300] + "...";
    }

    public static string? ExtractErrorCode(string? body)
    {
        var envelope = TryParseErrorEnvelope(body);
        if (envelope is null)
        {
            return null;
        }

        return ErrorCodeString(envelope.Error?.Code)
            ?? NonEmpty(envelope.Error?.Type)
            ?? NonEmpty(envelope.Error?.Status)
            ?? ErrorCodeString(envelope.Code)
            ?? NonEmpty(envelope.Type);
    }

    private static ProviderErrorEnvelope? TryParseErrorEnvelope(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(body, ProviderJsonContext.Default.ProviderErrorEnvelope);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? ErrorCodeString(JsonElement? code)
    {
        if (code is not { } element)
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.String => NonEmpty(element.GetString()),
            JsonValueKind.Number => element.GetRawText(),
            _ => null,
        };
    }

    public static ProviderRequestException CreateStreamError(JsonElement error)
    {
        string? message = null;
        string? type = null;
        string? status = null;
        string? code = null;
        int? numericStatus = null;

        if (error.ValueKind == JsonValueKind.Object)
        {
            message = TryGetString(error, "message");
            type = TryGetString(error, "type");
            status = TryGetString(error, "status");
            if (error.TryGetProperty("code", out var codeElement))
            {
                code = ErrorCodeString(codeElement);
                if (codeElement.ValueKind == JsonValueKind.Number && codeElement.TryGetInt32(out var parsedStatus))
                {
                    numericStatus = parsedStatus;
                }
            }
        }
        else if (error.ValueKind == JsonValueKind.String)
        {
            message = error.GetString();
        }

        var errorCode = code ?? type ?? status;
        var retryable = (numericStatus is { } statusCode && IsRetryableStatus(statusCode))
            || (errorCode is not null
                && (errorCode.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
                    || errorCode.Contains("overloaded", StringComparison.OrdinalIgnoreCase)
                    || errorCode.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
                    || errorCode.Contains("timeout", StringComparison.OrdinalIgnoreCase)));
        var authFailure = numericStatus is 401 or 403
            || (errorCode is not null && errorCode.Contains("auth", StringComparison.OrdinalIgnoreCase));

        return new ProviderRequestException(
            message ?? "Provider stream error",
            statusCode: numericStatus,
            errorCode: errorCode,
            retryable: retryable,
            isAuthenticationFailure: authFailure);
    }

    public static JsonDocument ParseSseJson(string data, string providerLabel)
    {
        try
        {
            return JsonDocument.Parse(data);
        }
        catch (JsonException ex)
        {
            throw new ProviderRequestException($"Invalid JSON in {providerLabel} stream: {ex.Message}", inner: ex);
        }
    }

    public static string? TryGetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public static long? TryGetLong(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out var l))
            {
                return l;
            }

            if (value.TryGetDouble(out var d))
            {
                return (long)d;
            }
        }

        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static int? TryGetInt(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i))
        {
            return i;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static bool TryGetBool(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.True;

    public static string? JoinText(IReadOnlyList<ContentPart> parts, string separator = "\n")
    {
        string? single = null;
        StringBuilder? builder = null;
        foreach (var part in parts)
        {
            if (part is not TextPart text)
            {
                continue;
            }

            if (builder is null)
            {
                if (single is null)
                {
                    single = text.Text;
                    continue;
                }

                builder = new StringBuilder(single);
            }

            builder.Append(separator).Append(text.Text);
        }

        return builder?.ToString() ?? single;
    }

    public static string DataUrl(ImagePart image)
        => $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Data)}";

    public static bool TryWriteJsonObject(Utf8JsonWriter writer, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            document.RootElement.WriteTo(writer);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Writes a JSON schema object, falling back to <c>{"type":"object","properties":{}}</c>.</summary>
    public static void WriteJsonSchema(Utf8JsonWriter writer, string? schema)
    {
        if (TryWriteJsonObject(writer, schema))
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("type", "object");
        writer.WriteStartObject("properties");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>Writes tool-call arguments as an object, falling back to <c>{"_raw": args}</c>.</summary>
    public static void WriteToolInputObject(Utf8JsonWriter writer, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }

        if (TryWriteJsonObject(writer, argumentsJson))
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("_raw", argumentsJson);
        writer.WriteEndObject();
    }

    public static bool TryWriteRawJsonElement(Utf8JsonWriter writer, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            document.RootElement.WriteTo(writer);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? NonEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;
}
