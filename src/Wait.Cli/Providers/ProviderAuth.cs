using Wait.Cli.Config;

namespace Wait.Cli.Providers;

/// <summary>
/// Provider identity, endpoint and credential resolution shared by the protocol clients.
/// Environment lookups go through an injectable dictionary so auth rules stay unit-testable.
/// </summary>
internal static class ProviderAuth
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
        => ResolveApiKey(request, api, static name => Environment.GetEnvironmentVariable(name));

    /// <summary>
    /// Environment-injectable overload of <see cref="ResolveApiKey(ModelRequest, string)"/>.
    /// </summary>
    public static string? ResolveApiKey(ModelRequest request, string api, IReadOnlyDictionary<string, string> env)
    {
        ArgumentNullException.ThrowIfNull(env);
        return ResolveApiKey(request, api, name => env.TryGetValue(name, out var value) ? value : null);
    }

    private static string? ResolveApiKey(ModelRequest request, string api, Func<string, string?> getEnvironmentVariable)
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
            var value = getEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }

            throw new MissingApiKeyException(provider.Name, envName);
        }

        if (api == GoogleGenAiApi)
        {
            var gemini = getEnvironmentVariable("GEMINI_API_KEY");
            if (!string.IsNullOrWhiteSpace(gemini))
            {
                return gemini.Trim();
            }

            var google = getEnvironmentVariable("GOOGLE_API_KEY");
            if (!string.IsNullOrWhiteSpace(google))
            {
                return google.Trim();
            }

            throw new MissingApiKeyException(provider.Name, "GEMINI_API_KEY");
        }

        var defaultEnv = DefaultApiKeyEnv(api, provider.Name);
        var envValue = getEnvironmentVariable(defaultEnv);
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
}
