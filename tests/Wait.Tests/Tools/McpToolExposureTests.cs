using Wait.Cli.Config;
using Wait.Cli.Tools.Mcp;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class McpToolExposureTests
{
    [Fact]
    public void Plan_Defaults_DefersServersOverTwelveTools()
    {
        var plan = McpToolExposure.Plan(new CodeModeConfig(), [
            new McpServerToolLoad(12, 1000),
            new McpServerToolLoad(13, 1000),
        ]);

        Assert.Equal([false, true], plan);
    }

    [Fact]
    public void Plan_SchemaTokenBudget_DefersServersThatDoNotFitCumulatively()
    {
        var plan = McpToolExposure.Plan(new CodeModeConfig { MaxDirectSchemaTokens = 8000 }, [
            new McpServerToolLoad(2, 5000),
            new McpServerToolLoad(2, 4000),
            new McpServerToolLoad(2, 1000),
        ]);

        Assert.Equal([false, true, false], plan);
    }

    [Fact]
    public void Plan_SingleServerPastBudget_IsDeferred()
    {
        var plan = McpToolExposure.Plan(new CodeModeConfig { MaxDirectSchemaTokens = 8000 }, [
            new McpServerToolLoad(1, 9000),
        ]);

        Assert.Equal([true], plan);
    }

    [Fact]
    public void Plan_DisabledOrUnlimited_KeepsEverythingDirect()
    {
        var disabled = McpToolExposure.Plan(new CodeModeConfig { Enabled = false }, [
            new McpServerToolLoad(200, 1_000_000),
        ]);
        Assert.Equal([false], disabled);

        var unlimited = McpToolExposure.Plan(new CodeModeConfig
        {
            MaxDirectToolsPerServer = 0,
            MaxDirectSchemaTokens = 0,
        }, [new McpServerToolLoad(200, 1_000_000)]);
        Assert.Equal([false], unlimited);
    }

    [Fact]
    public void Plan_ExplicitlyEnabledCodeMode_StillAppliesThresholds()
    {
        var plan = McpToolExposure.Plan(new CodeModeConfig { Enabled = true }, [
            new McpServerToolLoad(13, 100),
            new McpServerToolLoad(2, 100),
        ]);

        Assert.Equal([true, false], plan);
    }

    [Fact]
    public void ShouldExposeCodeModeTools_FollowsTriStateEnabled()
    {
        Assert.False(McpToolExposure.ShouldExposeCodeModeTools(new CodeModeConfig(), 0));
        Assert.True(McpToolExposure.ShouldExposeCodeModeTools(new CodeModeConfig(), 1));
        Assert.True(McpToolExposure.ShouldExposeCodeModeTools(new CodeModeConfig { Enabled = true }, 0));
        Assert.False(McpToolExposure.ShouldExposeCodeModeTools(new CodeModeConfig { Enabled = false }, 5));
        Assert.False(McpToolExposure.ShouldExposeCodeModeTools(null, 0));
        Assert.True(McpToolExposure.ShouldExposeCodeModeTools(null, 2));
    }
}
