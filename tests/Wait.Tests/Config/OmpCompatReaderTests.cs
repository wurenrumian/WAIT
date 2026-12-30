using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Config;

public sealed class OmpCompatReaderTests
{
    [Fact]
    public void ParseModelsYaml_ExtractsMultiApiMagpieModels()
    {
        const string sample = """
            providers:
              magpie:
                api: openai-completions
                auth: none
                # magpie comment
                baseUrl: http://127.0.0.1:3425/v1
                compat:
                  promptCacheSessionHeader: x-session-affinity
                fallbackImageCountBudget: 24
                models:
                  - contextWindow: 1048576
                    id: auto/deepseek-v4.1-flash
                    input:
                      - text
                      - image
                    maxTokens: 393216
                    name: DeepSeek V4.1 Flash · routing group
                    reasoning: true
                    thinking:
                      efforts:
                        - low
                        - high
                        - max
                      mode: effort
                  - api: openai-responses
                    contextWindow: 922000
                    id: auto/gpt-6.3-astra
                    input:
                      - text
                    maxTokens: 128000
                    name: GPT-6.3 Astra
                    reasoning: true
                  - api: anthropic-messages
                    contextWindow: 200000
                    id: claude-sonnet
                    maxTokens: 64000
                    name: Claude Sonnet
            """;

        var (providers, models) = OmpCompatReader.ParseModelsYaml(sample);

        var p = Assert.Single(providers);
        Assert.Equal("magpie", p.Name);
        Assert.Equal("openai-completions", p.DefaultApi);
        Assert.Equal("http://127.0.0.1:3425/v1", p.BaseUrl);
        Assert.Equal("none", p.Auth);
        Assert.Equal("x-session-affinity", p.PromptCacheSessionHeader);
        Assert.Equal(24, p.FallbackImageCountBudget);

        Assert.Equal(3, models.Count);

        Assert.Equal("magpie/auto/deepseek-v4.1-flash", models[0].FullId);
        Assert.Equal("openai-completions", models[0].Api);
        Assert.True(models[0].Vision);
        Assert.True(models[0].Reasoning);
        Assert.Equal(1048576, models[0].ContextWindow);
        Assert.Equal(["low", "high", "max"], models[0].ThinkingEfforts);

        Assert.Equal("magpie/auto/gpt-6.3-astra", models[1].FullId);
        Assert.Equal("openai-responses", models[1].Api);
        Assert.False(models[1].Vision);

        Assert.Equal("magpie/claude-sonnet", models[2].FullId);
        Assert.Equal("anthropic-messages", models[2].Api);
    }

    [Fact]
    public void ParseDefaultModelFromConfigYaml_ReadsModelRolesDefault()
    {
        const string config = """
            modelRoles:
              default: magpie/auto/deepseek-v4.1-flash
            symbolPreset: nerd
            """;

        var model = OmpCompatReader.ParseDefaultModelFromConfigYaml(config);
        Assert.Equal("magpie/auto/deepseek-v4.1-flash", model);
    }
}
