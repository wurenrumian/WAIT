using System.Globalization;
using System.Text;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Xunit;

namespace Wait.Tests.Context;

public sealed class ToolOutputTruncatorTests
{
    private static ToolOutputConfig Defaults() => new();

    [Fact]
    public void Truncate_EmptyOrNull_ReturnsEmptyWithoutRef()
    {
        using var temp = new TempOverflow();
        var truncator = new ToolOutputTruncator(Defaults(), temp.Store);

        foreach (var raw in new[] { null!, "", })
        {
            var result = truncator.Truncate(raw);
            Assert.Equal(string.Empty, result.Text);
            Assert.Null(result.Ref);
            Assert.False(result.Truncated);
            Assert.Equal(0, result.OriginalBytes);
            Assert.Equal(0, result.TokensBefore);
            Assert.Equal(0, result.TokensAfter);
        }
    }

    [Fact]
    public void Truncate_SmallOutput_StaysInlineWithoutRef()
    {
        using var temp = new TempOverflow();
        var truncator = new ToolOutputTruncator(Defaults(), temp.Store);
        const string raw = "hello\nworld\n";

        var result = truncator.Truncate(raw);

        Assert.Equal(raw, result.Text);
        Assert.Null(result.Ref);
        Assert.False(result.Truncated);
        Assert.Equal(Encoding.UTF8.GetByteCount(raw), result.OriginalBytes);
        Assert.Equal(TokenEstimator.Estimate(raw), result.TokensBefore);
        Assert.Equal(result.TokensBefore, result.TokensAfter);
        Assert.Equal(0, temp.Store.Count);
    }

    [Fact]
    public void Truncate_LongLine_ClampsAndAppendsEllipsis()
    {
        using var temp = new TempOverflow();
        var options = Defaults();
        var truncator = new ToolOutputTruncator(options, temp.Store);
        var longLine = new string('中', 2000);
        var raw = longLine + "\nshort line";

        var result = truncator.Truncate(raw);

        Assert.Null(result.Ref);
        Assert.True(result.Truncated);
        var lines = result.Text.Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.EndsWith("…", lines[0]);
        Assert.True(lines[0].Length <= options.MaxLineChars);
        Assert.DoesNotContain('\uFFFD', result.Text);
        Assert.Equal(longLine.Length, raw.Split('\n')[0].Length);
        Assert.Equal("short line", lines[1]);
        Assert.Equal(Encoding.UTF8.GetByteCount(raw), result.OriginalBytes);
    }

    [Fact]
    public void Truncate_ExactInlineLimit_DoesNotSpill()
    {
        using var temp = new TempOverflow();
        var options = Defaults();
        options.InlineMaxBytes = 100;
        var truncator = new ToolOutputTruncator(options, temp.Store);
        var raw = new string('a', 100);

        var result = truncator.Truncate(raw);

        Assert.Null(result.Ref);
        Assert.False(result.Truncated);
        Assert.Equal(raw, result.Text);
        Assert.Equal(100, result.OriginalBytes);
        Assert.Equal(0, temp.Store.Count);
    }

    [Fact]
    public void Truncate_OverInlineLimit_SpillsRawAndInlinesHeadTailMarker()
    {
        using var temp = new TempOverflow();
        var truncator = new ToolOutputTruncator(Defaults(), temp.Store);
        var sb = new StringBuilder();
        for (var i = 0; i < 4000; i++)
        {
            sb.Append("line ").Append(i.ToString("D5", CultureInfo.InvariantCulture)).Append(" abcdefghijklmnopqrstuvwxyz\n");
        }

        var raw = sb.ToString();
        Assert.True(Encoding.UTF8.GetByteCount(raw) > 100_000);

        var result = truncator.Truncate(raw);

        Assert.True(result.Truncated);
        Assert.Equal("local://0.log", result.Ref);
        Assert.Equal(Encoding.UTF8.GetByteCount(raw), result.OriginalBytes);
        Assert.True(temp.Store.TryRead(result.Ref!, out var stored));
        Assert.Equal(raw, stored);

        Assert.Contains("local://0.log", result.Text);
        Assert.Contains("bytes omitted", result.Text);
        Assert.Contains("use read with path \"local://0.log\"", result.Text);
        Assert.Contains("line 00000", result.Text);
        Assert.Contains("line 03999", result.Text);
        Assert.DoesNotContain("line 02000", result.Text);
        Assert.True(result.TokensAfter < result.TokensBefore);
        Assert.True(result.Text.Length < raw.Length / 2);
    }

    [Fact]
    public void ToolOutputTruncator_ShortManyLines_DoesNotEmitZeroByteOmittedMarker()
    {
        using var temp = new TempOverflow();
        var options = Defaults();
        options.MaxLines = 2000;
        options.TailLines = 500;
        var truncator = new ToolOutputTruncator(options, temp.Store);
        var raw = string.Join('\n', Enumerable.Range(0, 2500).Select(i => $"line-{i:D5}"));
        Assert.True(Encoding.UTF8.GetByteCount(raw) < options.InlineMaxBytes);

        var result = truncator.Truncate(raw);

        Assert.True(result.Truncated);
        Assert.NotNull(result.Ref);
        Assert.DoesNotContain("[... 0 bytes omitted", result.Text);
        Assert.Contains("bytes omitted", result.Text);
        Assert.Contains("local://0.log", result.Text);
        Assert.True(temp.Store.TryRead(result.Ref!, out var stored));
        Assert.Equal(raw, stored);
        Assert.True(result.Text.Length < raw.Length);
        Assert.Contains("line-00000", result.Text);
        Assert.Contains("line-02499", result.Text);
        Assert.DoesNotContain("line-01750", result.Text);
    }

    [Fact]
    public void Truncate_MultipleSpills_UseIncrementingLogIndexes()
    {
        using var temp = new TempOverflow();
        var options = Defaults();
        options.InlineMaxBytes = 100;
        var truncator = new ToolOutputTruncator(options, temp.Store);
        var raw = new string('x', 500);

        var first = truncator.Truncate(raw);
        var second = truncator.Truncate(raw);

        Assert.Equal("local://0.log", first.Ref);
        Assert.Equal("local://1.log", second.Ref);
        Assert.Equal(2, temp.Store.Count);
    }

    [Fact]
    public void Truncate_MultibyteSpill_NeverSplitsUtf8OrSurrogates()
    {
        using var temp = new TempOverflow();
        var options = Defaults();
        options.HeadBytes = 101;
        options.TailBytes = 103;
        options.TailLines = 3;
        var truncator = new ToolOutputTruncator(options, temp.Store);
        var raw = string.Concat(Enumerable.Repeat("中文😀测试数据", 4000));

        var result = truncator.Truncate(raw);

        Assert.Equal("local://0.log", result.Ref);
        Assert.DoesNotContain('\uFFFD', result.Text);
        Assert.Equal(result.Text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(result.Text)));
        Assert.True(temp.Store.TryRead(result.Ref!, out var stored));
        Assert.Equal(raw, stored);
    }

    [Fact]
    public void Truncate_SkillResourceMarker_NeverTruncatesOrSpills()
    {
        using var temp = new TempOverflow();
        var options = Defaults();
        options.InlineMaxBytes = 100;
        var truncator = new ToolOutputTruncator(options, temp.Store);
        var raw = "<!-- skill:alpha -->\n" + string.Join('\n', Enumerable.Repeat(new string('s', 200), 100));

        var result = truncator.Truncate(raw);

        Assert.Equal(raw, result.Text);
        Assert.Null(result.Ref);
        Assert.False(result.Truncated);
        Assert.Equal(Encoding.UTF8.GetByteCount(raw), result.OriginalBytes);
        Assert.Equal(TokenEstimator.Estimate(raw), result.TokensAfter);
        Assert.Equal(0, temp.Store.Count);
    }
}
