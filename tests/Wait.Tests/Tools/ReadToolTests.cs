using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Tests.Platform;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class ReadToolTests
{
    [Fact]
    public async Task Read_SkillUri_ReturnsMarkerAndBody()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-read-skill-" + Guid.NewGuid().ToString("N"));
        var skillDir = Path.Combine(root, "alpha");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(
            Path.Combine(skillDir, "SKILL.md"),
            "---\nname: alpha\ndescription: Alpha skill\n---\nALPHA-BODY-LINE\nsecond line\n");
        try
        {
            using var h = new ToolHarness(new WaitConfig
            {
                Skills = [root],
                Shell = new ShellConfig { Kind = "auto", TimeoutMs = 15000 },
                ToolOutput = new ToolOutputConfig(),
                Images = new ImagesConfig(),
            });

            var result = await h.RunAsync("read", h.Args(("path", "skill://alpha")));

            Assert.False(result.IsError);
            Assert.StartsWith("<!-- skill:alpha -->\n", result.Output);
            Assert.Contains("ALPHA-BODY-LINE", result.Output);
            Assert.Contains("second line", result.Output);
            Assert.Equal(Path.Combine(skillDir, "SKILL.md"), Assert.Single(result.Locations!).Path);

            var missing = await h.RunAsync("read", h.Args(("path", "skill://nope")));
            Assert.True(missing.IsError);
            Assert.Contains("Skill not found", missing.Output);

            var bad = await h.RunAsync("read", h.Args(("path", "skill://../escape")));
            Assert.True(bad.IsError);
            Assert.Contains("Invalid skill URI", bad.Output);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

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
        Assert.Contains("[Showing lines 3-4 of 10. Next offset: 5. Use offset/limit to read more.]", result.Output);
    }

    [Fact]
    public async Task Read_DefaultLimitIs2000Lines()
    {
        using var h = new ToolHarness();
        var lines = string.Join('\n', Enumerable.Range(1, 2050).Select(i => $"line {i}"));
        File.WriteAllText(h.PathInCwd("long.txt"), lines);

        var result = await h.RunAsync("read", h.Args(("path", "long.txt")));

        Assert.False(result.IsError);
        Assert.Contains("2000| line 2000", result.Output);
        Assert.DoesNotContain("line 2001", result.Output);
        Assert.Contains("[Showing lines 1-2000 of 2050. Next offset: 2001. Use offset/limit to read more.]", result.Output);
    }

    [Fact]
    public async Task Read_PageByteLimit_TruncatesAndSuggestsNextOffset()
    {
        var config = new WaitConfig
        {
            Shell = new ShellConfig { Kind = "auto", TimeoutMs = 15000 },
            ToolOutput = new ToolOutputConfig { ReadMaxPageBytes = 120 },
            Images = new ImagesConfig(),
        };
        using var h = new ToolHarness(config);
        var lines = string.Join('\n', Enumerable.Range(1, 10).Select(i => $"line {i:D2}-" + new string('x', 30)));
        File.WriteAllText(h.PathInCwd("paged.txt"), lines);

        var result = await h.RunAsync("read", h.Args(("path", "paged.txt")));

        Assert.False(result.IsError);
        Assert.Contains("   1| line 01-", result.Output);
        Assert.Contains("   2| line 02-", result.Output);
        Assert.DoesNotContain("   3|", result.Output);
        Assert.Contains("[Showing lines 1-2 of 10. Next offset: 3. Use offset/limit to read more.]", result.Output);
    }

    [Fact]
    public async Task Read_LongLine_IsTruncatedWithMarker()
    {
        using var h = new ToolHarness();
        var longLine = new string('a', 2000) + new string('b', 500);
        File.WriteAllText(h.PathInCwd("wide.txt"), longLine);

        var result = await h.RunAsync("read", h.Args(("path", "wide.txt")));

        Assert.False(result.IsError);
        Assert.Contains("   1| " + new string('a', 2000) + "… [line truncated]", result.Output);
        Assert.DoesNotContain(new string('b', 100), result.Output);
    }

    [Fact]
    public async Task Read_Directory_ReturnsNonRecursiveListing()
    {
        using var h = new ToolHarness();
        var dir = h.PathInCwd("listing");
        Directory.CreateDirectory(Path.Combine(dir, "dir2"));
        Directory.CreateDirectory(Path.Combine(dir, "dir2", "nested"));
        File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
        File.WriteAllText(Path.Combine(dir, "z.md"), "z");

        var result = await h.RunAsync("read", h.Args(("path", "listing")));

        Assert.False(result.IsError);
        Assert.Equal("read", result.Kind);
        Assert.Equal("a.txt\ndir2/\nz.md", result.Output);
        Assert.Single(result.Locations!);
        Assert.Equal(dir, result.Locations![0].Path);
    }

    [Fact]
    public async Task Read_EmptyDirectory_ReturnsEmptyMarker()
    {
        using var h = new ToolHarness();
        Directory.CreateDirectory(h.PathInCwd("emptydir"));

        var result = await h.RunAsync("read", h.Args(("path", "emptydir")));

        Assert.False(result.IsError);
        Assert.Equal("(empty directory)", result.Output);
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

    [Fact]
    public async Task ReadSkill_RespectsSkillsDisableConfig()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-read-skill-disabled-" + Guid.NewGuid().ToString("N"));
        var skillDir = Path.Combine(root, "alpha");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(
            Path.Combine(skillDir, "SKILL.md"),
            "---\nname: alpha\ndescription: Alpha skill\n---\nALPHA-BODY\n");
        try
        {
            using var h = new ToolHarness(new WaitConfig
            {
                Skills = [root],
                SkillsOptions = new SkillsOptionsConfig { Disable = true },
                Shell = new ShellConfig { Kind = "auto", TimeoutMs = 15000 },
                ToolOutput = new ToolOutputConfig(),
                Images = new ImagesConfig(),
            });

            var result = await h.RunAsync("read", h.Args(("path", "skill://alpha")));

            Assert.True(result.IsError);
            Assert.Contains("Skill not found", result.Output);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task ReadTool_Utf16BomTextFile_NotRejectedAsBinary()
    {
        using var h = new ToolHarness();
        var bytes = new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes("hello utf16\n")).ToArray();
        File.WriteAllBytes(h.PathInCwd("utf16.txt"), bytes);

        var result = await h.RunAsync("read", h.Args(("path", "utf16.txt")));

        Assert.False(result.IsError, result.Output);
        Assert.Contains("hello utf16", result.Output);
    }

    [Fact]
    public void ResolvePath_DriveRelativeWindowsPath_UsesCwdDrive()
    {
        var type = typeof(Wait.Cli.Tools.Builtin.ReadTool).Assembly.GetType("Wait.Cli.Tools.Builtin.ToolArguments", throwOnError: true)!;
        var method = type.GetMethod("TryResolvePath", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        if (!OperatingSystem.IsWindows())
        {
            Assert.NotNull(method);
            return;
        }

        var cwd = @"R:\work\proj";
        var args = new object?[] { cwd, @"\foo\bar.txt", null, null };
        var ok = (bool)method.Invoke(null, args)!;
        Assert.True(ok);
        Assert.Equal(@"R:\foo\bar.txt", args[2]);

        var nulArgs = new object?[] { cwd, "bad\0name", null, null };
        Assert.False((bool)method.Invoke(null, nulArgs)!);

        var reservedArgs = new object?[] { cwd, "CON.txt", null, null };
        Assert.False((bool)method.Invoke(null, reservedArgs)!);
    }

    [Fact]
    public async Task Read_VeryLongLine_IsTruncatedWithoutReadingWholeLineIntoMemory()
    {
        using var h = new ToolHarness();
        var line = new string('x', 300_000);
        File.WriteAllText(h.PathInCwd("huge-line.txt"), line);

        var result = await h.RunAsync("read", h.Args(("path", "huge-line.txt")));

        Assert.False(result.IsError, result.Output);
        Assert.Contains("… [line truncated]", result.Output);
        Assert.True(result.Output.Length < 5000, $"output length {result.Output.Length}");
    }
}
