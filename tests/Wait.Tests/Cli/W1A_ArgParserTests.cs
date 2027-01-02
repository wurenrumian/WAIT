using Wait.Cli.Cli;
using Xunit;

namespace Wait.Tests.Cli;

public sealed class W1A_ArgParserTests
{
    [Fact]
    public void Version_AfterSubcommand_DoesNotHijackCommand()
    {
        Assert.Equal(CliCommandKind.Acp, ArgParser.Parse(["acp", "--version"]).Kind);
        Assert.Equal(CliCommandKind.Doctor, ArgParser.Parse(["doctor", "--version"]).Kind);
        Assert.Equal(CliCommandKind.Memory, ArgParser.Parse(["memory", "--version"]).Kind);
        Assert.Equal(CliCommandKind.Version, ArgParser.Parse(["--version"]).Kind);
        Assert.Equal(CliCommandKind.Version, ArgParser.Parse(["version"]).Kind);
    }

    [Fact]
    public void UnknownCommand_IsReportedAsUnknownWithError()
    {
        var parsed = ArgParser.Parse(["bogus"]);
        Assert.Equal(CliCommandKind.Unknown, parsed.Kind);
        Assert.NotNull(parsed.Error);
        Assert.Contains("bogus", parsed.Error, StringComparison.Ordinal);

        var none = ArgParser.Parse([]);
        Assert.Equal(CliCommandKind.Help, none.Kind);
        Assert.Null(none.Error);

        var acp = ArgParser.Parse(["acp"]);
        Assert.Equal(CliCommandKind.Acp, acp.Kind);
        Assert.Null(acp.Error);
    }

    [Fact]
    public void Acp_ParsesUntrustedProjectFlag()
    {
        var parsed = ArgParser.Parse(["acp", "--untrusted-project", "--config", "overlay.jsonc"]);
        Assert.Equal(CliCommandKind.Acp, parsed.Kind);
        Assert.True(parsed.UntrustedProject);
        Assert.Equal("overlay.jsonc", parsed.ConfigPath);

        var plain = ArgParser.Parse(["acp"]);
        Assert.False(plain.UntrustedProject);
    }

    [Fact]
    public void ConfigOption_IsParsed_AndMissingValueIsError()
    {
        var ok = ArgParser.Parse(["acp", "--config", "overlay.jsonc", "--trace-file", "t.log"]);
        Assert.Null(ok.Error);
        Assert.Equal("overlay.jsonc", ok.ConfigPath);
        Assert.Equal("t.log", ok.TraceFile);

        var missing = ArgParser.Parse(["acp", "--config"]);
        Assert.NotNull(missing.Error);
        Assert.Contains("--config", missing.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingTraceFileValue_IsReportedAsError()
    {
        var missing = ArgParser.Parse(["acp", "--trace-file"]);
        Assert.Equal(CliCommandKind.Acp, missing.Kind);
        Assert.NotNull(missing.Error);
        Assert.Contains("--trace-file", missing.Error, StringComparison.Ordinal);

        var empty = ArgParser.Parse(["acp", "--trace-file="]);
        Assert.NotNull(empty.Error);
        Assert.Contains("--trace-file", empty.Error, StringComparison.Ordinal);

        var ok = ArgParser.Parse(["acp", "--trace-file", "C:\\temp\\t.log"]);
        Assert.Null(ok.Error);
        Assert.Equal("C:\\temp\\t.log", ok.TraceFile);
    }
}
