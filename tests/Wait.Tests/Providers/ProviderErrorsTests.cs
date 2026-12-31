using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

public sealed class ProviderErrorsTests
{
    [Theory]
    [InlineData("HTTP 400: maximum context length exceeded", 400)]
    [InlineData("HTTP 400: This model's maximum context length is 128000 tokens", 400)]
    [InlineData("HTTP 400: prompt is too long: 210000 tokens > 200000 maximum", 400)]
    [InlineData("HTTP 400: input length exceeds the model limit", 400)]
    [InlineData("HTTP 400: too many tokens in request", 400)]
    [InlineData("HTTP 400: please reduce the length of the messages", 400)]
    [InlineData("HTTP 400: request too large for model", 400)]
    [InlineData("HTTP 400: input is too long", 400)]
    [InlineData("HTTP 400: input exceeds the model's maximum context", 400)]
    [InlineData("HTTP 400: context_length_exceeded", 400)]
    [InlineData("HTTP 413: payload has too many tokens", 413)]
    [InlineData("HTTP 413: input exceeds model context", 413)]
    public void ContextOverflow_Phrases_ClassifyAsContextOverflow(string message, int status)
    {
        var ex = new ProviderRequestException(message, statusCode: status);

        var info = ProviderErrors.Classify(ex);

        Assert.Equal(ProviderErrorKind.ContextOverflow, info.Kind);
        Assert.False(info.Retryable);
        Assert.True(ProviderErrors.IsContextOverflow(ex));
    }

    [Fact]
    public void PayloadTooLarge_413_IsNotContextOverflow()
    {
        var ex = new ProviderRequestException("HTTP 413: payload too large", statusCode: 413);

        var info = ProviderErrors.Classify(ex);

        Assert.Equal(ProviderErrorKind.PayloadTooLarge, info.Kind);
        Assert.False(info.Retryable);
        Assert.False(ProviderErrors.IsContextOverflow(ex));
    }

    [Fact]
    public void RateLimit_429_PreservesRetryAfter()
    {
        var ex = new ProviderRequestException("HTTP 429: rate limit exceeded", statusCode: 429, retryAfterMs: 1500);

        var info = ProviderErrors.Classify(ex);

        Assert.Equal(ProviderErrorKind.RateLimit, info.Kind);
        Assert.True(info.Retryable);
        Assert.Equal(1500, info.RetryAfterMs);
        Assert.False(ProviderErrors.IsContextOverflow(ex));
    }

    [Fact]
    public void RateLimit_MessageOnly_ClassifiesAsRateLimit()
    {
        var ex = new ProviderRequestException("Too many requests, quota exhausted");

        var info = ProviderErrors.Classify(ex);

        Assert.Equal(ProviderErrorKind.RateLimit, info.Kind);
        Assert.True(info.Retryable);
    }

    [Fact]
    public void AuthMissing_401_And_Messages()
    {
        var byStatus = ProviderErrors.Classify(new ProviderRequestException("HTTP 401: nope", statusCode: 401));
        var byMessage = ProviderErrors.Classify(new ProviderRequestException("Invalid API key provided"));
        var unauthorized = ProviderErrors.Classify(new ProviderRequestException("Unauthorized"));

        Assert.Equal(ProviderErrorKind.AuthMissing, byStatus.Kind);
        Assert.False(byStatus.Retryable);
        Assert.Equal(ProviderErrorKind.AuthMissing, byMessage.Kind);
        Assert.False(byMessage.Retryable);
        Assert.Equal(ProviderErrorKind.AuthMissing, unauthorized.Kind);
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(529)]
    public void Overloaded_Statuses_AreRetryable(int status)
    {
        var ex = new ProviderRequestException($"HTTP {status}: oops", statusCode: status, retryAfterMs: 250);

        var info = ProviderErrors.Classify(ex);

        Assert.Equal(ProviderErrorKind.Overloaded, info.Kind);
        Assert.True(info.Retryable);
        Assert.Equal(250, info.RetryAfterMs);
    }

    [Fact]
    public void ServerError_500_IsServerErrorAndRetryable()
    {
        var info = ProviderErrors.Classify(new ProviderRequestException("HTTP 500: internal error", statusCode: 500));

        Assert.Equal(ProviderErrorKind.ServerError, info.Kind);
        Assert.True(info.Retryable);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(504)]
    public void TimeoutStatuses_AreRetryableServerErrors(int status)
    {
        var info = ProviderErrors.Classify(new ProviderRequestException($"HTTP {status}: timeout", statusCode: status));

        Assert.Equal(ProviderErrorKind.ServerError, info.Kind);
        Assert.True(info.Retryable);
    }

    [Fact]
    public void RetryableFlag_IsRespected_ForUnknownAndBadRequest()
    {
        var unknown = ProviderErrors.Classify(new ProviderRequestException("transient glitch", retryable: true));
        var badRequest = ProviderErrors.Classify(new ProviderRequestException("HTTP 409: conflict", statusCode: 409, retryable: true));

        Assert.True(unknown.Retryable);
        Assert.True(badRequest.Retryable);
    }

    [Fact]
    public void Overloaded_MessageOnly()
    {
        var info = ProviderErrors.Classify(new ProviderRequestException("Service unavailable: overloaded"));

        Assert.Equal(ProviderErrorKind.Overloaded, info.Kind);
        Assert.True(info.Retryable);
    }

    [Fact]
    public void ServerError_Other5xx_IsRetryable()
    {
        var info = ProviderErrors.Classify(new ProviderRequestException("HTTP 504: gateway timeout", statusCode: 504));
        Assert.Equal(ProviderErrorKind.ServerError, info.Kind);
        Assert.True(info.Retryable);
    }

    [Fact]
    public void Conflict409_WithoutRetryableFlag_IsNotRetryable()
    {
        var info = ProviderErrors.Classify(new ProviderRequestException("HTTP 409: conflict", statusCode: 409));

        Assert.Equal(ProviderErrorKind.BadRequest, info.Kind);
        Assert.False(info.Retryable);
    }

    [Fact]
    public void BadRequest_Other4xx_IsNotRetryable()
    {
        var info = ProviderErrors.Classify(new ProviderRequestException("HTTP 404: model not found", statusCode: 404));

        Assert.Equal(ProviderErrorKind.BadRequest, info.Kind);
        Assert.False(info.Retryable);
    }

    [Fact]
    public void Unknown_IsNotRetryable()
    {
        var ex = new ProviderRequestException("something odd happened");
        var info = ProviderErrors.Classify(ex);

        Assert.Equal(ProviderErrorKind.Unknown, info.Kind);
        Assert.False(info.Retryable);
        Assert.Null(info.RetryAfterMs);
        Assert.False(ProviderErrors.IsContextOverflow(ex));
    }
}
