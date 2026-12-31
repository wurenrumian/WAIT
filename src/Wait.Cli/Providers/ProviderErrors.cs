namespace Wait.Cli.Providers;

public enum ProviderErrorKind
{
    Unknown,
    ContextOverflow,
    PayloadTooLarge,
    RateLimit,
    AuthMissing,
    Overloaded,
    ServerError,
    BadRequest,
}

public sealed record ProviderErrorInfo(ProviderErrorKind Kind, bool Retryable, int? RetryAfterMs, string Message);

/// <summary>Classifies provider/HTTP failures by status code and error message text.</summary>
public static class ProviderErrors
{
    private static readonly string[] ContextOverflowMarkers =
    [
        "context length",
        "context_length_exceeded",
        "maximum context length",
        "prompt is too long",
        "input is too long",
        "input length exceeds",
        "too many tokens",
        "reduce the length of the messages",
        "request too large",
        "exceeds the model's maximum context",
        "context window",
    ];

    private static readonly string[] RateLimitMarkers =
    [
        "rate limit",
        "rate_limit",
        "too many requests",
        "quota",
    ];

    private static readonly string[] AuthMarkers =
    [
        "api key",
        "api_key",
        "unauthorized",
        "authentication",
    ];

    private static readonly string[] OverloadedMarkers =
    [
        "overloaded",
        "service unavailable",
        "over capacity",
    ];

    public static ProviderErrorInfo Classify(ProviderRequestException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        var message = ex.Message ?? string.Empty;
        var text = string.IsNullOrEmpty(ex.ErrorCode) ? message : message + " " + ex.ErrorCode;
        var status = ex.StatusCode;

        if (status == 429)
        {
            return new ProviderErrorInfo(ProviderErrorKind.RateLimit, true, ex.RetryAfterMs, message);
        }

        if (status is 400 or 413 or 422 or null)
        {
            if (ContainsAny(text, ContextOverflowMarkers)
                || (status == 413 && ContainsAny(text, ["token", "context"])))
            {
                return new ProviderErrorInfo(ProviderErrorKind.ContextOverflow, false, null, message);
            }

            if (status == 413)
            {
                return new ProviderErrorInfo(ProviderErrorKind.PayloadTooLarge, false, null, message);
            }
        }

        if (ContainsAny(text, RateLimitMarkers))
        {
            return new ProviderErrorInfo(ProviderErrorKind.RateLimit, true, ex.RetryAfterMs, message);
        }

        if (status is 401 or 403 || ex.IsAuthenticationFailure || ContainsAny(text, AuthMarkers))
        {
            return new ProviderErrorInfo(ProviderErrorKind.AuthMissing, false, null, message);
        }

        if (status is 408 or 504 or 500)
        {
            return new ProviderErrorInfo(ProviderErrorKind.ServerError, true, ex.RetryAfterMs, message);
        }

        if (status is 502 or 503 or 529 || ContainsAny(text, OverloadedMarkers))
        {
            return new ProviderErrorInfo(ProviderErrorKind.Overloaded, true, ex.RetryAfterMs, message);
        }

        if (status is >= 500 and <= 599)
        {
            return new ProviderErrorInfo(ProviderErrorKind.ServerError, true, ex.RetryAfterMs, message);
        }

        if (status is >= 400 and <= 499)
        {
            return new ProviderErrorInfo(ProviderErrorKind.BadRequest, ex.Retryable, ex.Retryable ? ex.RetryAfterMs : null, message);
        }

        return new ProviderErrorInfo(ProviderErrorKind.Unknown, ex.Retryable, ex.Retryable ? ex.RetryAfterMs : null, message);
    }

    public static bool IsContextOverflow(ProviderRequestException ex)
        => Classify(ex).Kind == ProviderErrorKind.ContextOverflow;

    private static bool ContainsAny(string text, string[] markers)
    {
        foreach (var marker in markers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
