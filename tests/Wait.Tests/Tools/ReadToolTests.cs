using System.Text;
using System.Text.Json;
using Wait.Cli.Context;
using Wait.Tests.Platform;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class ReadToolTests
{
    [Fact]
    public async Task Read_RelativePath_ReturnsNumberedLinesAndLocation()
    {
        using var h = new ToolHarness();
        File.WriteAllText(h.PathInCwd("note.txt"), "alpha\nbeta\ngamma\n");

        var result = await h.RunAsync("read", h.Args(("path", "note.txt")));

        Assert.False(result.IsError);
        Assert.Equal("read", result.Kind);
        Assert.Contains("   1| alpha", result.Output);
        Assert.Contains("   2| beta", result.Output);
        Assert.Contains("   3| gamma", result.Output);
        Assert.Single(result.Locations!);
        Assert.Equal(h.PathInCwd("note.txt"), result.Locations![0].Path);
    }

    [Fact]
    public async Task Read_AbsolutePath_Works()
    {
        using var h = new ToolHarness();
        var absolute = Path.Combine(Path.GetTempPath(), $"w8-read-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(absolute, "absolute content");

            var result = await h.RunAsync("read", h.Args(("path", absolute)));

            Assert.False(result.IsError);
            Assert.Contains("   1| absolute content", result.Output);
        }
        finally
        {
            File.Delete(absolute);
        }
    }

    [Fact]
    public async Task Read_OffsetAndLimit_ShowsTruncationHint()
    {
        using var h = new ToolHarness();
        var lines = string.Join('\n', Enumerable.Range(1, 10).Select(i => $"line {i}"));
        File.WriteAllText(h.PathInCwd("ten.txt"), lines);

        var result = await h.RunAsync("read", h.Args(("path", "ten.txt"), ("offset", 3), ("limit", 2)));

        Assert.False(result.IsError);
        Assert.Contains("   3| line 3", result.Output);
        Assert.Contains("   4| line 4", result.Output);
        Assert.DoesNotContain("line 5", result.Output);
        Assert.Contains("[Showing lines 3-4 of 10. Use offset/limit to read more.]", result.Output);
    }

    [Fact]
    public async Task Read_DefaultLimitIs300Lines()
    {
        using var h = new ToolHarness();
        var lines = string.Join('\n', Enumerable.Range(1, 350).Select(i => $"line {i}"));
        File.WriteAllText(h.PathInCwd("long.txt"), lines);

        var result = await h.RunAsync("read", h.Args(("path", "long.txt")));

        Assert.False(result.IsError);
        Assert.Contains(" 300| line 300", result.Output);
        Assert.DoesNotContain("line 301", result.Output);
        Assert.Contains("[Showing lines 1-300 of 350. Use offset/limit to read more.]", result.Output);
    }

    [Fact]
    public async Task Read_EmptyFile_ReturnsEmptyMarker()
    {
        using var h = new ToolHarness();
        File.WriteAllText(h.PathInCwd("empty.txt"), string.Empty);

        var result = await h.RunAsync("read", h.Args(("path", "empty.txt")));

        Assert.False(result.IsError);
        Assert.Equal("(empty file)", result.Output);
    }

    [Fact]
    public async Task Read_MissingFile_ReturnsErrorWithPath()
    {
        using var h = new ToolHarness();

        var result = await h.RunAsync("read", h.Args(("path", "nope.txt")));

        Assert.True(result.IsError);
        Assert.Contains("nope.txt", result.Output);
    }

    [Fact]
    public async Task Read_BinaryFile_ReportsBinary()
    {
        using var h = new ToolHarness();
        File.WriteAllBytes(h.PathInCwd("data.bin"), new byte[] { 0x41, 0x00, 0x42 });

        var result = await h.RunAsync("read", h.Args(("path", "data.bin")));

        Assert.True(result.IsError);
        Assert.Contains("binary", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Read_LocalOverflowLog_RoundTrips()
    {
        using var h = new ToolHarness();
        var store = new OverflowStore(h.LogsDirectory);
        var uri = store.Write("log line one\nlog line two\n");

        var result = await h.RunAsync("read", h.Args(("path", uri)));

        Assert.False(result.IsError);
        Assert.Contains("   1| log line one", result.Output);
        Assert.Contains("   2| log line two", result.Output);
    }

    [Theory]
    [InlineData("local://a.log")]
    [InlineData("local://../x")]
    [InlineData("local://sub/1.log")]
    [InlineData("local://-1.log")]
    public async Task Read_InvalidLocalUri_IsRejected(string uri)
    {
        using var h = new ToolHarness();

        var result = await h.RunAsync("read", h.Args(("path", uri)));

        Assert.True(result.IsError);
        Assert.Contains("local", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Read_MissingLocalLog_ReturnsError()
    {
        using var h = new ToolHarness();

        var result = await h.RunAsync("read", h.Args(("path", "local://42.log")));

        Assert.True(result.IsError);
        Assert.Contains("local://42.log", result.Output);
    }

    [Fact]
    public async Task Read_ImageFile_ReturnsImagePartAndDimensions()
    {
        using var h = new ToolHarness();
        var png = PngTestImage.CreateRgb(3, 2);
        await File.WriteAllBytesAsync(h.PathInCwd("pic.png"), png);

        var result = await h.RunAsync("read", h.Args(("path", "pic.png")));

        Assert.False(result.IsError);
        Assert.NotNull(result.Images);
        var image = Assert.Single(result.Images!);
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal(png, image.Data);
        Assert.Contains("Image:", result.Output);
        Assert.Contains("3x2", result.Output);
        Assert.Contains($"{png.Length} bytes", result.Output);
    }

    [Fact]
    public async Task Read_BadArguments_ReturnErrors()
    {
        using var h = new ToolHarness();

        var nonObject = await h.RunAsync("read", JsonDocument.Parse("[1,2]").RootElement.Clone());
        Assert.True(nonObject.IsError);

        var missing = await h.RunAsync("read", h.Args());
        Assert.True(missing.IsError);
        Assert.Contains("path", missing.Output);

        var badLimit = await h.RunAsync("read", h.Args(("path", "x.txt"), ("limit", 0)));
        Assert.True(badLimit.IsError);

        var wrongType = await h.RunAsync("read", h.Args(("path", 123)));
        Assert.True(wrongType.IsError);
    }

    [Fact]
    public void Read_PermissionMetadata()
    {
        using var h = new ToolHarness();
        Assert.True(h.Registry.TryGet("read", out var tool));
        Assert.Equal("read", tool.Name);
        Assert.Equal("read", tool.PermissionAction);
        using var doc = JsonDocument.Parse("{\"path\":\"src/a.cs\"}");
        Assert.Equal("src/a.cs", tool.PermissionResource(doc.RootElement, h.Cwd));
    }
}
