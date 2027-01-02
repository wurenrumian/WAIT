using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wait.Cli.Providers;

/// <summary>HTTP status/error payload parsing and secret scrubbing for provider failures.</summary>
internal static partial class ProviderErrorParser
{
    public const int MaxErrorBodyBytes = 32 * 1024;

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

    public static async Task<string> ReadErrorBodyAsync(HttpContent content, CancellationToken ct)
    {
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(MaxErrorBodyBytes);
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
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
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
            message = ProviderJsonHelpers.TryGetString(error, "message");
            type = ProviderJsonHelpers.TryGetString(error, "type");
            status = ProviderJsonHelpers.TryGetString(error, "status");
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
            ScrubSecrets(message ?? "Provider stream error", apiKey: null),
            statusCode: numericStatus,
            errorCode: errorCode,
            retryable: retryable,
            isAuthenticationFailure: authFailure);
    }

    private static string? NonEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;
}
