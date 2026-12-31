using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wait.Cli.Config;
using Wait.Cli.Transport;

namespace Wait.Cli.Providers;

/// <summary>Shared HTTP/auth/JSON/error helpers for provider clients.</summary>
internal static partial class ProviderHttp
{
    public const int MaxErrorBodyBytes = 32 * 1024;
    private const int MaxRetryAttempts = 3;
    private const int BaseRetryDelayMs = 100;
    private const int MaxRetryDelayMs = 30_000;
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
        => OutputBudget.FitMaxTokens(request);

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

    public static Uri ParseUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            throw new ProviderRequestException($"Invalid provider URL: {value}");
        }

        return uri;
    }

    public static string ToolResultText(ToolResultPart result)
    {
        var content = result.Content ?? string.Empty;
        if (!result.IsError)
        {
            return content;
        }

        return content.Length == 0 ? "Error" : "Error: " + content;
    }

    public static HttpContent CreateJsonContent(Action<Utf8JsonWriter> writeBody)
    {
        var content = new PooledJsonHttpContent(writeBody);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    public static HttpRequestMessage CreateRequest(
        ModelRequest request,
        Uri uri,
        HttpContent content,
        Action<HttpRequestMessage, HttpContent>? applyAuth = null)
    {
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

    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient http,
        ModelRequest request,
        string? apiKey,
        Uri uri,
        Action<Utf8JsonWriter> writeBody,
        Action<HttpRequestMessage, HttpContent>? applyAuth,
        CancellationToken ct)
    {
        var timeoutMs = request.Provider.TimeoutMs;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var content = CreateJsonContent(writeBody);
            using var message = CreateRequest(request, uri, content, applyAuth);
            using CancellationTokenSource? timeoutCts = timeoutMs is > 0
                ? new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Min(timeoutMs.Value, int.MaxValue)))
                : null;
            using CancellationTokenSource? linkedCts = timeoutCts is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            var attemptToken = linkedCts?.Token ?? ct;

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, attemptToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                var timeoutError = new ProviderRequestException("Provider request timed out", retryable: true, inner: ex);
                if (attempt < MaxRetryAttempts)
                {
                    await DelayRetryAsync(null, attempt, ct).ConfigureAwait(false);
                    continue;
                }

                throw timeoutError;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                var transportError = new ProviderRequestException($"Provider request failed: {ex.Message}", retryable: true, inner: ex);
                if (attempt < MaxRetryAttempts)
                {
                    await DelayRetryAsync(null, attempt, ct).ConfigureAwait(false);
                    continue;
                }

                throw transportError;
            }

            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            var status = (int)response.StatusCode;
            var retryAfterMs = ParseRetryAfter(response.Headers);
            if (IsRetryableStatus(status) && attempt < MaxRetryAttempts)
            {
                response.Dispose();
                await DelayRetryAsync(retryAfterMs, attempt, ct).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                var errorBody = await ReadErrorBodyAsync(response.Content, ct).ConfigureAwait(false);
                throw CreateHttpError(response, errorBody, apiKey);
            }
        }
    }

    public static async Task<Stream> OpenSseStreamAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return new RetryableStream(stream);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new ProviderRequestException("Provider request timed out", retryable: true, inner: ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new ProviderRequestException($"Provider stream failed: {ex.Message}", retryable: true, inner: ex);
        }
    }

    public static ProviderRequestException CreateHttpError(HttpResponseMessage response, string body, string? apiKey = null)
    {
        var status = (int)response.StatusCode;
        var message = ScrubSecrets(ExtractErrorMessage(body) ?? response.ReasonPhrase ?? "Request failed", apiKey);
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
        => status is 408 or 429 || status is >= 500 and <= 599;

    public static string ScrubSecrets(string? text, string? apiKey)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var result = text;
        if (!string.IsNullOrEmpty(apiKey))
        {
            result = result.Replace(apiKey, "[REDACTED]", StringComparison.Ordinal);
        }

        result = BearerTokenRegex().Replace(result, "Bearer [REDACTED]");
        result = SecretSkRegex().Replace(result, "[REDACTED]");
        result = SecretGoogleRegex().Replace(result, "[REDACTED]");
        return result;
    }

    [GeneratedRegex(@"Bearer\s+[^\s""',}]+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"sk-[A-Za-z0-9_\-]{4,}")]
    private static partial Regex SecretSkRegex();

    [GeneratedRegex(@"AIza[0-9A-Za-z_\-]{4,}")]
    private static partial Regex SecretGoogleRegex();

    private static async Task DelayRetryAsync(int? retryAfterMs, int attempt, CancellationToken ct)
    {
        long delayMs;
        if (retryAfterMs is >= 0)
        {
            delayMs = Math.Min(retryAfterMs.Value, MaxRetryDelayMs);
        }
        else
        {
            delayMs = Math.Min(MaxRetryDelayMs, (long)BaseRetryDelayMs << Math.Min(attempt - 1, 10));
        }

        if (delayMs > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
        }
    }

    private static async Task<string> ReadErrorBodyAsync(HttpContent content, CancellationToken ct)
    {
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(MaxErrorBodyBytes);
            try
            {
                var total = 0;
                while (total < MaxErrorBodyBytes)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(total, MaxErrorBodyBytes - total), ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                }

                return Encoding.UTF8.GetString(buffer, 0, total);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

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

    public static JsonDocument ParseSseJson(ReadOnlyMemory<byte> dataUtf8, string providerLabel)
    {
        try
        {
            return JsonDocument.Parse(dataUtf8);
        }
        catch (JsonException ex)
        {
            throw new ProviderRequestException($"Invalid JSON in {providerLabel} stream: {ex.Message}", inner: ex);
        }
    }

    /// <summary>UTF-8 byte equivalent of <see cref="string.IsNullOrWhiteSpace(string)"/> for SSE payloads.</summary>
    public static bool IsNullOrWhiteSpaceUtf8(ReadOnlyMemory<byte> dataUtf8)
    {
        var span = dataUtf8.Span;
        if (span.Length == 0)
        {
            return true;
        }

        foreach (var b in span)
        {
            if (b > 0x7F)
            {
                return string.IsNullOrWhiteSpace(Encoding.UTF8.GetString(span));
            }

            if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n' && b != 0x0B && b != 0x0C)
            {
                return false;
            }
        }

        return true;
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

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes <c>"propertyName":"data:&lt;mime&gt;;base64,&lt;base64&gt;"</c> by encoding the data URL
    /// straight into a pooled UTF-8 buffer, avoiding megabyte UTF-16 base64 strings.
    /// </summary>
    public static void WriteDataUrlProperty(Utf8JsonWriter writer, string propertyName, ImagePart image)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(image);
        writer.WritePropertyName(propertyName);

        var mime = image.MimeType ?? string.Empty;
        var data = image.Data;
        var prefixCapacity = 5 + Utf8NoBom.GetMaxByteCount(mime.Length) + 8;
        var base64Length = ((data.Length + 2) / 3) * 4;
        var rented = ArrayPool<byte>.Shared.Rent(prefixCapacity + base64Length);
        try
        {
            var span = rented.AsSpan();
            "data:"u8.CopyTo(span);
            var written = 5;
            written += Utf8NoBom.GetBytes(mime, span[written..]);
            ";base64,"u8.CopyTo(span[written..]);
            written += 8;
            Base64.EncodeToUtf8(data, span[written..], out _, out var base64Written);
            writer.WriteStringValue(span[..(written + base64Written)]);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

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

    private static readonly ConditionalWeakTable<string, CachedSchema> SchemaCache = new();

    private sealed class CachedSchema(byte[]? utf8)
    {
        public byte[]? Utf8 { get; } = utf8;
    }

    /// <summary>Writes a JSON schema object, falling back to <c>{"type":"object","properties":{}}</c>.</summary>
    public static void WriteJsonSchema(Utf8JsonWriter writer, string? schema)
    {
        if (!string.IsNullOrWhiteSpace(schema))
        {
            if (!SchemaCache.TryGetValue(schema, out var cached))
            {
                cached = SchemaCache.GetValue(schema, static s => new CachedSchema(ValidateSchemaUtf8(s)));
            }

            if (cached.Utf8 is { } utf8)
            {
                writer.WriteRawValue(utf8, skipInputValidation: true);
                return;
            }
        }

        writer.WriteStartObject();
        writer.WriteString("type", "object");
        writer.WriteStartObject("properties");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static byte[]? ValidateSchemaUtf8(string schema)
    {
        try
        {
            using var document = JsonDocument.Parse(schema);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return Encoding.UTF8.GetBytes(schema);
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

    private static string? NonEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private sealed class PooledJsonHttpContent : HttpContent
    {
        private PooledByteBufferWriter? _buffer;
        private readonly int _length;

        public PooledJsonHttpContent(Action<Utf8JsonWriter> writeBody)
        {
            var buffer = new PooledByteBufferWriter(1024);
            try
            {
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writeBody(writer);
                }

                _length = buffer.WrittenCount;
                _buffer = buffer;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var buffer = Volatile.Read(ref _buffer) ?? throw new ObjectDisposedException(nameof(PooledJsonHttpContent));
            await stream.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Exchange(ref _buffer, null)?.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class RetryableStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return inner.Read(buffer, offset, count);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw Wrap(ex);
            }
        }

        public override int Read(Span<byte> buffer)
        {
            try
            {
                return inner.Read(buffer);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw Wrap(ex);
            }
        }

        public override int ReadByte()
        {
            try
            {
                return inner.ReadByte();
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw Wrap(ex);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw Wrap(ex);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
            => base.DisposeAsync();

        private static ProviderRequestException Wrap(Exception ex)
            => new($"Provider stream interrupted: {ex.Message}", retryable: true, inner: ex);
    }
}
