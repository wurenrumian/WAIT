using System.Globalization;
using System.Text.RegularExpressions;
using Wait.Cli.Dialect;
using Xunit;

namespace Wait.Tests.Dialect;

[Collection("TimingSensitive")]
public sealed class OrcaAcpDialectTests
{
    private readonly OrcaAcpDialect _dialect = new();

    [Fact]
    public void ProtocolVersion_MustBeIntegerOne()
    {
        Assert.Equal(1, _dialect.ProtocolVersion);
    }

    [Fact]
    public void ModelReplies_MatchOrcaRegexes()
    {
        var setReply = _dialect.FormatModelSetReply("magpie/auto/deepseek-v4.1-flash");
        var match = Regex.Match(setReply, @"^Model set to (\S+)\.$");
        Assert.True(match.Success);
        Assert.Equal("magpie/auto/deepseek-v4.1-flash", match.Groups[1].Value);

        var unknown = _dialect.FormatUnknownModelReply("nope/x");
        Assert.Matches(@"^Unknown model: ", unknown);
    }

    [Fact]
    public void ContextReport_MatchesOrcaGBmExactFormat()
    {
        var report = _dialect.FormatContextReport(200_000, [
            new ContextCategory("System", 3_000),
            new ContextCategory("Messages", 17_000),
            new ContextCategory("Auto-compact buf", 30_000),
            new ContextCategory("Free", 150_000),
        ]);

        var lines = report.Split('\n');
        Assert.Equal(5, lines.Length);

        // fwC = /^Context window: (\d+) tokens \((\d+)% used\)$/u
        var headerMatch = Regex.Match(lines[0], @"^Context window: (\d+) tokens \((\d+)% used\)$");
        Assert.True(headerMatch.Success, $"Header failed GBm regex: {lines[0]}");
        Assert.Equal("200000", headerMatch.Groups[1].Value);
        Assert.Equal("10", headerMatch.Groups[2].Value);

        // gwC = /^ {2}(\S.*?) +\[[\u2588\u2591]+\] +\d+% +(\d+) tokens$/u
        var rowRegex = new Regex(@"^ {2}(\S.*?) +\[[\u2588\u2591]+\] +\d+% +(\d+) tokens$");
        for (var i = 1; i < lines.Length; i++)
        {
            Assert.True(rowRegex.IsMatch(lines[i]), $"Row {i} failed GBm regex: '{lines[i]}'");
        }
    }

    [Fact]
    public void CompactionReply_MatchesOrcaQwCRegexWithTrailingSpace()
    {
        var reply = _dialect.FormatCompactionComplete(180_000, 24_000, "Compacted 12 turns.");
        var match = Regex.Match(reply, @"^Compaction complete\. Tokens: (\d+) -> (\d+) ");
        Assert.True(match.Success, $"Reply failed qwC regex: {reply}");
        Assert.Equal("180000", match.Groups[1].Value);
        Assert.Equal("24000", match.Groups[2].Value);
    }

    [Fact]
    public void FormatContextReport_UnderNonEnglishCulture_UsesInvariantDigits()
    {
        var original = CultureInfo.CurrentCulture;
        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            var weird = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            weird.NumberFormat.NegativeSign = "~";
            weird.NumberFormat.PositiveSign = "+";
            CultureInfo.CurrentCulture = weird;
            CultureInfo.CurrentUICulture = weird;

            var report = _dialect.FormatContextReport(200_000, [new ContextCategory("Messages", 20_000)]);
            Assert.Contains("Context window: 200000 tokens (10% used)", report, StringComparison.Ordinal);
            Assert.Contains(" 10% 20000 tokens", report, StringComparison.Ordinal);

            var compaction = _dialect.FormatCompactionComplete(-180_000, -24_000, "Compacted.");
            Assert.Contains("Tokens: -180000 -> -24000 ", compaction, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    [Fact]
    public void Errors_HaveExpectedOrcaCodesAndPayloads()
    {
        var busy = _dialect.CreateSessionBusyError();
        Assert.Equal(-32003, busy.Code);
        Assert.Equal("session_busy", busy.ErrorData?.GetProperty("reason").GetString());

        var unknownModel = _dialect.CreateUnknownAcpModelError("foo/bar");
        Assert.Equal(-32603, unknownModel.Code);
        Assert.StartsWith("Unknown ACP model: ", unknownModel.ErrorData?.GetProperty("details").GetString());
    }
}
