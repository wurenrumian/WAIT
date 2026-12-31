using Wait.Cli.Config;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

public sealed class OutputBudgetTests
{
    private static ModelRequest MakeRequest(
        long contextWindow,
        long maxOutput,
        long? maxOutputTokens = null,
        string systemPrompt = "",
        IReadOnlyList<ChatMessage>? messages = null,
        IReadOnlyList<ToolSpec>? tools = null)
    {
        var model = new ResolvedModel("p/m", "p", "openai-completions", "M", contextWindow, maxOutput, false, false, []);
        var provider = new ResolvedProvider("p", "openai-completions", "https://api.test/v1", "none", null, null, null, null);
        return new ModelRequest(model, provider, systemPrompt, messages ?? [], tools ?? [], MaxOutputTokens: maxOutputTokens);
    }

    [Fact]
    public void SmallPrompt_LargeWindow_KeepsRequestedCap()
    {
        var request = MakeRequest(1_000_000, maxOutput: 16_000, messages: [ProviderFixtures.User("hi")]);

        Assert.Equal(16_000, OutputBudget.FitMaxTokens(request));

        var overrideRequest = request with { MaxOutputTokens = 2_000 };
        Assert.Equal(2_000, OutputBudget.FitMaxTokens(overrideRequest));
    }

    [Fact]
    public void TightWindow_LowersCapToAvailableRoom()
    {
        var request = MakeRequest(
            4_096,
            maxOutput: 16_000,
            messages: [ProviderFixtures.User(new string('a', 8_000))]);

        var est = OutputBudget.EstimatePromptTokens(request);
        var padded = est + est / 10;
        var expected = (int)Math.Max(OutputBudget.MinFittedOutputTokens, 4_096 - padded - OutputBudget.OutputFitHeadroomTokens);

        var fitted = OutputBudget.FitMaxTokens(request);

        Assert.Equal(expected, fitted);
        Assert.True(fitted >= OutputBudget.MinFittedOutputTokens);
        Assert.True(padded + fitted + OutputBudget.OutputFitHeadroomTokens <= 4_096);
    }

    [Fact]
    public void UnknownWindow_KeepsRequestedCap()
    {
        var request = MakeRequest(0, maxOutput: 32_000, messages: [ProviderFixtures.User(new string('a', 40_000))]);

        Assert.Equal(32_000, OutputBudget.FitMaxTokens(request));
    }

    [Fact]
    public void TinyWindow_FloorsAtMinFittedOutputTokens()
    {
        var request = MakeRequest(100, maxOutput: 16_000, messages: [ProviderFixtures.User(new string('a', 40_000))]);

        Assert.Equal(OutputBudget.MinFittedOutputTokens, OutputBudget.FitMaxTokens(request));
    }

    [Fact]
    public void NonPositiveRequestedCap_ReturnsNull()
    {
        Assert.Null(OutputBudget.FitMaxTokens(MakeRequest(4_096, maxOutput: 0)));
        Assert.Null(OutputBudget.FitMaxTokens(MakeRequest(4_096, maxOutput: 16_000, maxOutputTokens: -5)));
    }

    [Fact]
    public void Estimate_CountsCjkPerChar_Framing_AndToolSchema()
    {
        var system = MakeRequest(4_096, 0, systemPrompt: "sys");
        var asciiMessages = new[] { ProviderFixtures.User(new string('a', 400)) };
        var cjkMessages = new[] { ProviderFixtures.User(new string('中', 400)) };
        var ascii = MakeRequest(4_096, 0, systemPrompt: "sys", messages: asciiMessages);
        var cjk = MakeRequest(4_096, 0, systemPrompt: "sys", messages: cjkMessages);

        // 400 ASCII chars ≈ 100 tokens; 400 CJK chars = 400 tokens.
        var asciiDelta = OutputBudget.EstimatePromptTokens(ascii) - OutputBudget.EstimatePromptTokens(system);
        var cjkDelta = OutputBudget.EstimatePromptTokens(cjk) - OutputBudget.EstimatePromptTokens(system);
        Assert.Equal(100 + OutputBudget.MessageFramingTokens, asciiDelta);
        Assert.Equal(400 + OutputBudget.MessageFramingTokens, cjkDelta);

        var schema = "{\"type\":\"object\",\"properties\":{\"city\":{\"type\":\"string\"}}}";
        var withTool = MakeRequest(
            4_096,
            0,
            messages: asciiMessages,
            tools: [new ToolSpec("get_weather", "Get weather", schema)]);
        var toolDelta = OutputBudget.EstimatePromptTokens(withTool) - OutputBudget.EstimatePromptTokens(ascii);

        Assert.True(toolDelta >= OutputBudget.MessageFramingTokens + schema.Length / 4);
    }

    [Fact]
    public void Estimate_ChargesFramingPerMessage_SystemAndTool()
    {
        var empty = MakeRequest(4_096, 0, messages: [ProviderFixtures.User(""), ProviderFixtures.User("")]);
        var tool = MakeRequest(4_096, 0, tools: [new ToolSpec("", "", "")]);

        Assert.Equal(3 * OutputBudget.MessageFramingTokens, OutputBudget.EstimatePromptTokens(empty));
        Assert.Equal(2 * OutputBudget.MessageFramingTokens, OutputBudget.EstimatePromptTokens(tool));
    }

    [Fact]
    public void FitMaxTokens_AppliesTenPercentEstimateMargin()
    {
        // est = 1000 + framing; padded = est + est/10.
        var request = MakeRequest(
            2_500,
            maxOutput: 16_000,
            maxOutputTokens: 1_400,
            messages: [ProviderFixtures.User(new string('a', 4_000))]);

        var est = OutputBudget.EstimatePromptTokens(request);
        var padded = est + est / 10;
        Assert.True(est + 1_400 + OutputBudget.OutputFitHeadroomTokens <= 2_500);
        Assert.True(padded + 1_400 + OutputBudget.OutputFitHeadroomTokens > 2_500);

        var fitted = OutputBudget.FitMaxTokens(request);
        Assert.Equal((int)(2_500 - padded - OutputBudget.OutputFitHeadroomTokens), fitted);
    }

    [Fact]
    public void FitMaxTokens_IsIdempotent()
    {
        var request = MakeRequest(4_096, maxOutput: 16_000, messages: [ProviderFixtures.User(new string('a', 8_000))]);
        var first = OutputBudget.FitMaxTokens(request);
        Assert.NotNull(first);

        var rerun = OutputBudget.FitMaxTokens(request with { MaxOutputTokens = first });
        Assert.Equal(first, rerun);
    }
}
