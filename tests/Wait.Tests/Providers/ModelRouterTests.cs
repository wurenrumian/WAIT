using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Wait.Cli.Config;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

[Collection("TimingSensitive")]
public sealed class ModelRouterTests
{
    [Theory]
    [InlineData("openai-completions", "https://api.test/v1", "https://api.test/v1/chat/completions")]
    [InlineData("openai-responses", "https://api.test/v1", "https://api.test/v1/responses")]
    [InlineData("anthropic-messages", "https://api.test/v1", "https://api.test/v1/messages")]
    [InlineData("anthropic-messages", "https://api.test", "https://api.test/messages")]
    [InlineData("google-generative-ai", "https://api.test/v1beta", "https://api.test/v1beta/models/model-1:streamGenerateContent?alt=sse")]
    public async Task Routes_ToProtocolEndpoint(string api, string baseUrl, string expectedUri)
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse(api));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            api,
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider(api, baseUrl: baseUrl, auth: "none"));

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal(expectedUri, captured.Uri.ToString());
    }

    [Fact]
    public async Task Routes_UsingModelApi_WhenProviderApiIsEmpty()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("openai-responses"));
        using var router = new ModelRouter(handler);
        var provider = ProviderFixtures.Provider("", baseUrl: "https://api.test/v1", auth: "none");
        var model = new ResolvedModel("test-provider/model-1", "test-provider", "openai-responses", "M", 1000, 0, false, false, []);
        var request = new ModelRequest(model, provider, string.Empty, [ProviderFixtures.User("hi")], []);

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        Assert.Equal("https://api.test/v1/responses", handler.Requests[0].Uri.ToString());
    }

    [Fact]
    public async Task UnknownApi_ThrowsProviderRequestException()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request("mystery-api", [ProviderFixtures.User("hi")]);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Contains("mystery-api", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("openai-completions", "https://api.openai.com/v1/chat/completions")]
    [InlineData("openai-responses", "https://api.openai.com/v1/responses")]
    [InlineData("anthropic-messages", "https://api.anthropic.com/v1/messages")]
    [InlineData("google-generative-ai", "https://generativelanguage.googleapis.com/v1beta/models/model-1:streamGenerateContent?alt=sse")]
    public async Task UsesOfficialDefaultBaseUrls(string api, string expectedUri)
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse(api));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            api,
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider(api, baseUrl: null, auth: "none"));

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        Assert.Equal(expectedUri, handler.Requests[0].Uri.ToString());
    }

    [Fact]
    public async Task ProviderHeaders_ArePassedThrough_AndOverrideAuthHeader()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("openai-responses"));
        using var router = new ModelRouter(handler);
        var provider = ProviderFixtures.Provider(
            "openai-responses",
            baseUrl: "https://api.test/v1",
            auth: null,
            apiKey: "sk-test",
            headers: new Dictionary<string, string>
            {
                ["Authorization"] = "Custom token",
                ["x-trace"] = "trace-1",
            });
        var request = ProviderFixtures.Request(
            "openai-responses",
            [ProviderFixtures.User("hi")],
            provider: provider);

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        var captured = handler.Requests[0];
        Assert.Equal("Custom token", captured.Header("Authorization"));
        Assert.Equal("trace-1", captured.Header("x-trace"));
    }

    [Fact]
    public async Task PromptCacheSessionHeader_IsOmittedWithoutSessionId()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("openai-completions"));
        using var router = new ModelRouter(handler);
        var provider = ProviderFixtures.Provider("openai-completions", auth: "none", sessionHeader: "x-session-affinity");
        var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")], provider: provider, sessionId: null);

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        Assert.Null(handler.Requests[0].Header("x-session-affinity"));
    }

    [Fact]
    public async Task MissingApiKey_ThrowsMissingApiKeyException_WithoutCallingHandler()
    {
        var envVar = "WAIT_TEST_MISSING_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(envVar, null);

        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
        using var router = new ModelRouter(handler);
        var provider = ProviderFixtures.Provider("openai-completions", auth: null, apiKeyEnv: envVar);
        var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")], provider: provider);

        var ex = await Assert.ThrowsAsync<MissingApiKeyException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Equal(ProviderFixtures.ProviderName, ex.ProviderName);
        Assert.Equal(envVar, ex.EnvVar);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ApiKeyEnv_IsReadFromEnvironment()
    {
        var envVar = "WAIT_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(envVar, "env-secret");
        try
        {
            var handler = new FakeHttpHandler(_ => TestHttp.ValidSse("openai-completions"));
            using var router = new ModelRouter(handler);
            var provider = ProviderFixtures.Provider("openai-completions", auth: null, apiKeyEnv: envVar);
            var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")], provider: provider);

            await ProviderFixtures.CollectAsync(router.StreamAsync(request));

            Assert.Equal("Bearer env-secret", handler.Requests[0].Header("Authorization"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, null);
        }
    }

    [Fact]
    public async Task DefaultOpenAiEnvVar_IsUsedWhenNoKeyOrApiKeyEnvConfigured()
    {
        var original = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", null);
            var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
            using (var router = new ModelRouter(handler))
            {
                var provider = ProviderFixtures.Provider("openai-completions", auth: null);
                var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")], provider: provider);
                var ex = await Assert.ThrowsAsync<MissingApiKeyException>(
                    async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
                Assert.Equal(ProviderFixtures.ProviderName, ex.ProviderName);
                Assert.Equal("OPENAI_API_KEY", ex.EnvVar);
            }

            Environment.SetEnvironmentVariable("OPENAI_API_KEY", "openai-env-secret");
            var handler2 = new FakeHttpHandler(_ => TestHttp.ValidSse("openai-completions"));
            using (var router = new ModelRouter(handler2))
            {
                var provider = ProviderFixtures.Provider("openai-completions", auth: null);
                var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")], provider: provider);
                await ProviderFixtures.CollectAsync(router.StreamAsync(request));
                Assert.Equal("Bearer openai-env-secret", handler2.Requests[0].Header("Authorization"));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", original);
        }
    }

    [Fact]
    public async Task GoogleDefaultEnvVars_FallbackFromGeminiToGoogleApiKey()
    {
        var originalGemini = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        var originalGoogle = Environment.GetEnvironmentVariable("GOOGLE_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("GEMINI_API_KEY", null);
            Environment.SetEnvironmentVariable("GOOGLE_API_KEY", null);
            var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
            using (var router = new ModelRouter(handler))
            {
                var provider = ProviderFixtures.Provider("google-generative-ai", baseUrl: "https://api.test/v1beta", auth: null);
                var request = ProviderFixtures.Request("google-generative-ai", [ProviderFixtures.User("hi")], provider: provider);
                var ex = await Assert.ThrowsAsync<MissingApiKeyException>(
                    async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
                Assert.Equal("GEMINI_API_KEY", ex.EnvVar);
            }

            Environment.SetEnvironmentVariable("GOOGLE_API_KEY", "google-env-secret");
            var handler2 = new FakeHttpHandler(_ => TestHttp.ValidSse("google-generative-ai"));
            using (var router = new ModelRouter(handler2))
            {
                var provider = ProviderFixtures.Provider("google-generative-ai", baseUrl: "https://api.test/v1beta", auth: null);
                var request = ProviderFixtures.Request("google-generative-ai", [ProviderFixtures.User("hi")], provider: provider);
                await ProviderFixtures.CollectAsync(router.StreamAsync(request));
                Assert.Equal("google-env-secret", handler2.Requests[0].Header("x-goog-api-key"));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GEMINI_API_KEY", originalGemini);
            Environment.SetEnvironmentVariable("GOOGLE_API_KEY", originalGoogle);
        }
    }

    [Fact]
    public async Task Dispose_PreventsFurtherRequests()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
        var router = new ModelRouter(handler);
        router.Dispose();
        router.Dispose();
        var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")]);

        Assert.Throws<ObjectDisposedException>(() => router.StreamAsync(request));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Transient429WithRetryAfter_RetriesAndSucceeds()
    {
        var attempts = 0;
        var handler = new FakeHttpHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                return TestHttp.Json(
                    "{\"error\":{\"message\":\"slow down\"}}",
                    (HttpStatusCode)429,
                    response => response.Headers.TryAddWithoutValidation("retry-after-ms", "1"));
            }

            return TestHttp.Sse(TestHttp.SseData(
                "{\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}",
                "[DONE]"));
        });
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-completions", auth: null, apiKey: "sk-retry"));

        var events = await ProviderFixtures.CollectAsync(router.StreamAsync(request));

        Assert.Equal([new TextDeltaEvent("ok"), new CompletedEvent("end_turn")], events);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
        Assert.Equal("Bearer sk-retry", handler.Requests[1].Header("Authorization"));
    }

    [Fact]
    public async Task RetryAttemptsOne_DoesNotRetryRetryableStatus()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Json(
            "{\"error\":{\"message\":\"slow down\"}}",
            (HttpStatusCode)429,
            response => response.Headers.TryAddWithoutValidation("retry-after-ms", "1")));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-completions", auth: null, apiKey: "sk-retry") with { RetryAttempts = 1 });

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));

        Assert.True(ex.Retryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task MidStreamIOException_WrappedAsRetryableProviderRequestException()
    {
        var sse = TestHttp.SseData("{\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}");
        var handler = new FakeHttpHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FailingStream(Encoding.UTF8.GetBytes(sse))),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return response;
        });
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")]);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.True(ex.Retryable);
        Assert.IsType<IOException>(ex.InnerException);
    }

    [Fact]
    public async Task ErrorBody_ScrubsApiKeyAndBearerToken()
    {
        const string apiKey = "sk-live-secret-123";
        var handler = new FakeHttpHandler(_ => TestHttp.Json(
            "{\"error\":{\"message\":\"bad key sk-live-secret-123 Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig google AIzaSyA1234567890\"}}",
            HttpStatusCode.Unauthorized));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-completions", auth: null, apiKey: apiKey));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.DoesNotContain(apiKey, ex.Message);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", ex.Message);
        Assert.DoesNotContain("AIzaSyA1234567890", ex.Message);
        Assert.Contains("[REDACTED]", ex.Message);
    }

    [Fact]
    public async Task ErrorBody_IsBoundedTo32KiB()
    {
        var huge = new string('z', 100_000);
        var handler = new FakeHttpHandler(_ => TestHttp.Json(
            huge,
            HttpStatusCode.Unauthorized));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-completions", auth: null, apiKey: "sk-key"));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.True(ex.Message.Length < 400);
    }

    [Fact]
    public async Task ExternalHandler_NotDisposedByRouter()
    {
        var handler = new TrackedHandler();
        var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")]);

        await ProviderFixtures.CollectAsync(router.StreamAsync(request));
        router.Dispose();

        Assert.False(handler.Disposed);
    }

    [Fact]
    public async Task InvalidBaseUrl_ThrowsProviderRequestException()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
        using var router = new ModelRouter(handler);
        var request = ProviderFixtures.Request(
            "openai-completions",
            [ProviderFixtures.User("hi")],
            provider: ProviderFixtures.Provider("openai-completions", baseUrl: "not a url", auth: "none"));

        await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ProviderTimeoutMs_IsEnforced()
    {
        var handler = new SlowHandler();
        using var router = new ModelRouter(handler);
        var provider = ProviderFixtures.Provider("openai-completions", auth: "none") with { TimeoutMs = 20 };
        var request = ProviderFixtures.Request("openai-completions", [ProviderFixtures.User("hi")], provider: provider);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(router.StreamAsync(request)));
        Assert.True(ex.Retryable);
        Assert.Contains("timed out", ex.Message);
    }

    private sealed class TrackedHandler : HttpMessageHandler
    {
        public bool Disposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(TestHttp.ValidSse("openai-completions"));

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            return TestHttp.Sse(string.Empty);
        }
    }

    private sealed class FailingStream(byte[] initial) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < initial.Length)
            {
                var count = Math.Min(buffer.Length, initial.Length - _position);
                initial.AsSpan(_position, count).CopyTo(buffer.Span);
                _position += count;
                return ValueTask.FromResult(count);
            }

            throw new IOException("connection reset");
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_position < initial.Length)
            {
                var n = Math.Min(count, initial.Length - _position);
                initial.AsSpan(_position, n).CopyTo(buffer.AsSpan(offset, n));
                _position += n;
                return Task.FromResult(n);
            }

            throw new IOException("connection reset");
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
