using Wait.Cli.Config;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

public sealed class ProviderAuthTests
{
    private static ModelRequest Request(
        string api,
        string? auth = null,
        string? apiKey = null,
        string? apiKeyEnv = null,
        string? providerName = ProviderFixtures.ProviderName,
        string? baseUrl = "https://api.test/v1")
        => new(
            new ResolvedModel(ProviderFixtures.ModelId, providerName ?? "test-provider", api, "Test Model", 1_000_000, 0, false, false, []),
            new ResolvedProvider(providerName ?? "test-provider", api, baseUrl, auth, apiKeyEnv, apiKey, null, null),
            string.Empty,
            [ProviderFixtures.User("hi")],
            []);

    [Fact]
    public void AuthNone_ReturnsNull_EvenWhenKeyConfigured()
    {
        var request = Request("openai-completions", auth: "none", apiKey: "sk-ignored");

        Assert.Null(ProviderAuth.ResolveApiKey(request, ProviderAuth.OpenAiCompletionsApi, new Dictionary<string, string>()));
    }

    [Fact]
    public void ExplicitApiKey_IsTrimmed_AndTakesPrecedenceOverEnv()
    {
        var request = Request("openai-completions", apiKey: "  sk-explicit  ", apiKeyEnv: "MY_KEY");
        var env = new Dictionary<string, string> { ["MY_KEY"] = "sk-from-env" };

        Assert.Equal("sk-explicit", ProviderAuth.ResolveApiKey(request, ProviderAuth.OpenAiCompletionsApi, env));
    }

    [Fact]
    public void ApiKeyEnv_IsReadFromInjectedEnvironment()
    {
        var request = Request("openai-completions", apiKeyEnv: "MY_KEY");
        var env = new Dictionary<string, string> { ["MY_KEY"] = "  sk-injected  " };

        Assert.Equal("sk-injected", ProviderAuth.ResolveApiKey(request, ProviderAuth.OpenAiCompletionsApi, env));
    }

    [Fact]
    public void ApiKeyEnv_Missing_ThrowsMissingApiKeyException()
    {
        var request = Request("openai-completions", apiKeyEnv: "MY_KEY");

        var ex = Assert.Throws<MissingApiKeyException>(
            () => ProviderAuth.ResolveApiKey(request, ProviderAuth.OpenAiCompletionsApi, new Dictionary<string, string>()));
        Assert.Equal(ProviderFixtures.ProviderName, ex.ProviderName);
        Assert.Equal("MY_KEY", ex.EnvVar);
    }

    [Theory]
    [InlineData("openai-completions", ProviderAuth.OpenAiCompletionsApi, "OPENAI_API_KEY")]
    [InlineData("openai-responses", ProviderAuth.OpenAiResponsesApi, "OPENAI_API_KEY")]
    [InlineData("anthropic-messages", ProviderAuth.AnthropicMessagesApi, "ANTHROPIC_API_KEY")]
    [InlineData("openai-custom", "openai-custom", "OPENAI_API_KEY")]
    [InlineData("google-generative-ai", ProviderAuth.GoogleGenAiApi, "GEMINI_API_KEY")]
    public void DefaultEnv_UsesProtocolSpecificVariable(string providerApi, string resolveApi, string expectedEnv)
    {
        var request = Request(providerApi);
        var env = new Dictionary<string, string> { [expectedEnv] = "  value-" + expectedEnv + "  " };

        var key = ProviderAuth.ResolveApiKey(request, resolveApi, env);

        Assert.Equal("value-" + expectedEnv, key);
    }

    [Fact]
    public void Google_DefaultEnv_FallsBackToGoogleApiKey()
    {
        var request = Request("google-generative-ai");
        var env = new Dictionary<string, string> { ["GOOGLE_API_KEY"] = "google-key" };

        Assert.Equal("google-key", ProviderAuth.ResolveApiKey(request, ProviderAuth.GoogleGenAiApi, env));
    }

    [Fact]
    public void Google_DefaultEnv_Missing_ReportsGeminiVariable()
    {
        var request = Request("google-generative-ai");

        var ex = Assert.Throws<MissingApiKeyException>(
            () => ProviderAuth.ResolveApiKey(request, ProviderAuth.GoogleGenAiApi, new Dictionary<string, string>()));
        Assert.Equal("GEMINI_API_KEY", ex.EnvVar);
    }

    [Fact]
    public void CustomProvider_DefaultEnv_DerivesFromProviderName()
    {
        var request = Request("custom-api", providerName: "my-provider");

        Assert.Equal("MY_PROVIDER_API_KEY", ProviderAuth.DefaultApiKeyEnv("custom-api", "my-provider"));
    }

    [Fact]
    public void ResolveApi_PrefersModelApi_ElseProviderApi_AndTrims()
    {
        var withModelApi = Request("openai-completions") with
        {
            Provider = ProviderFixtures.Provider("anthropic-messages", auth: "none"),
            Model = ProviderFixtures.Model("openai-completions") with { Api = "  openai-responses  " },
        };
        Assert.Equal("openai-responses", ProviderAuth.ResolveApi(withModelApi));

        var withProviderFallback = Request("openai-completions") with
        {
            Provider = ProviderFixtures.Provider("  anthropic-messages  ", auth: "none"),
            Model = ProviderFixtures.Model(string.Empty),
        };
        Assert.Equal("anthropic-messages", ProviderAuth.ResolveApi(withProviderFallback));
    }

    [Fact]
    public void RawModelId_StripsProviderPrefixOnly()
    {
        var request = Request("openai-completions");
        Assert.Equal("model-1", ProviderAuth.RawModelId(request));

        var prefixed = Request("openai-completions") with
        {
            Model = ProviderFixtures.Model("openai-completions", id: "test-provider/deep/model"),
        };
        Assert.Equal("deep/model", ProviderAuth.RawModelId(prefixed));

        var unrelated = Request("openai-completions") with
        {
            Model = ProviderFixtures.Model("openai-completions", id: "other/model"),
        };
        Assert.Equal("other/model", ProviderAuth.RawModelId(unrelated));
    }

    [Fact]
    public void ResolveBaseUrl_UsesDefaultWhenBlank_AndTrimsTrailingSlash()
    {
        Assert.Equal(
            ProviderAuth.DefaultOpenAiBaseUrl,
            ProviderAuth.ResolveBaseUrl(ProviderFixtures.Provider("openai-completions", baseUrl: "   "), ProviderAuth.DefaultOpenAiBaseUrl));
        Assert.Equal(
            "https://api.test/v1",
            ProviderAuth.ResolveBaseUrl(ProviderFixtures.Provider("openai-completions", baseUrl: "  https://api.test/v1///  "), ProviderAuth.DefaultOpenAiBaseUrl));
    }

    [Fact]
    public void ProviderLabel_PrefersProviderName_ThenModelProvider_ThenFallback()
    {
        var named = Request("openai-completions");
        Assert.Equal(ProviderFixtures.ProviderName, ProviderAuth.ProviderLabel(named));

        var modelProvider = named with
        {
            Provider = ProviderFixtures.Provider("openai-completions", auth: "none") with { Name = string.Empty },
            Model = ProviderFixtures.Model("openai-completions") with { Provider = "model-provider" },
        };
        Assert.Equal("model-provider", ProviderAuth.ProviderLabel(modelProvider));

        var fallback = modelProvider with
        {
            Model = modelProvider.Model with { Provider = string.Empty },
        };
        Assert.Equal("provider", ProviderAuth.ProviderLabel(fallback));
    }
}
