using System.Net;
using Wait.Cli.Config;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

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
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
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
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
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
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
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
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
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
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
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
            var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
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
            var handler2 = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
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
            var handler2 = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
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
}
