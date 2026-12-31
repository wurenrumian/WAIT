using System.Text.Json;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class WriteEditToolTests
{
    [Fact]
    public async Task Write_CreatesNestedDirectoriesAndReportsBytes()
    {
        using var h = new ToolHarness();

        var result = await h.RunAsync("write", h.Args(
            ("path", "nested/dir/a.txt"),
            ("content", "hello world\n")));

        Assert.False(result.IsError);
        Assert.Equal("edit", result.Kind);
        Assert.Equal("Wrote 12 bytes to nested/dir/a.txt", result.Output);
        var full = h.PathInCwd("nested/dir/a.txt");
        Assert.Equal("hello world\n", await File.ReadAllTextAsync(full));
        Assert.Single(result.Locations!);
        Assert.Equal(full, result.Locations![0].Path);
        var createDiff = Assert.Single(result.Diffs!);
        Assert.Equal(full, createDiff.Path);
        Assert.Null(createDiff.OldText);
        Assert.Equal("hello world\n", createDiff.NewText);
    }

    [Fact]
    public async Task Write_OverwritesExistingFile()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("overwrite.txt");
        await File.WriteAllTextAsync(full, "long original content");

        var result = await h.RunAsync("write", h.Args(("path", "overwrite.txt"), ("content", "short")));

        Assert.False(result.IsError);
        Assert.Equal("short", await File.ReadAllTextAsync(full));
        var diff = Assert.Single(result.Diffs!);
        Assert.Equal("long original content", diff.OldText);
        Assert.Equal("short", diff.NewText);
    }

    [Fact]
    public async Task Write_BadArguments_ReturnErrors()
    {
        using var h = new ToolHarness();

        Assert.True((await h.RunAsync("write", JsonDocument.Parse("[]").RootElement.Clone())).IsError);
        Assert.True((await h.RunAsync("write", h.Args(("path", "a.txt")))).IsError);
        var wrongType = await h.RunAsync("write", h.Args(("path", "a.txt"), ("content", 5)));
        Assert.True(wrongType.IsError);
    }

    [Fact]
    public async Task Edit_UniqueReplacement_ReportsDiffAndLine()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("edit.txt");
        await File.WriteAllTextAsync(full, "line1\nfoo\nline3\n");

        var result = await h.RunAsync("edit", h.Args(
            ("path", "edit.txt"),
            ("oldString", "foo"),
            ("newString", "bar")));

        Assert.False(result.IsError);
        Assert.Equal("edit", result.Kind);
        Assert.Contains("@@ line 2 @@", result.Output);
        Assert.Contains("- foo", result.Output);
        Assert.Contains("+ bar", result.Output);
        Assert.Equal("line1\nbar\nline3\n", await File.ReadAllTextAsync(full));
        Assert.Single(result.Locations!);
        Assert.Equal(2, result.Locations![0].Line);
        Assert.Equal(full, result.Locations![0].Path);
        var diff = Assert.Single(result.Diffs!);
        Assert.Equal(full, diff.Path);
        Assert.Equal("line1\nfoo\nline3\n", diff.OldText);
        Assert.Equal("line1\nbar\nline3\n", diff.NewText);
    }

    [Fact]
    public async Task Edit_ManyReplacements_KeepsFullDiffForOrca()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("many.txt");
        var oldContent = string.Join("\n", Enumerable.Repeat("foo", 25)) + "\n";
        await File.WriteAllTextAsync(full, oldContent);

        var result = await h.RunAsync("edit", h.Args(
            ("path", "many.txt"),
            ("oldString", "foo"),
            ("newString", "bar"),
            ("replaceAll", true)));

        Assert.False(result.IsError);
        Assert.Contains("more changes omitted", result.Output);
        var diff = Assert.Single(result.Diffs!);
        Assert.Equal(oldContent, diff.OldText);
        Assert.Equal(string.Join("\n", Enumerable.Repeat("bar", 25)) + "\n", diff.NewText);
    }

    [Fact]
    public async Task Edit_ZeroMatches_ReturnsError()
    {
        using var h = new ToolHarness();
        await File.WriteAllTextAsync(h.PathInCwd("e.txt"), "alpha\nbeta\n");

        var result = await h.RunAsync("edit", h.Args(
            ("path", "e.txt"),
            ("oldString", "missing"),
            ("newString", "x")));

        Assert.True(result.IsError);
        Assert.Contains("not found", result.Output);
        Assert.Equal("alpha\nbeta\n", await File.ReadAllTextAsync(h.PathInCwd("e.txt")));
    }

    [Fact]
    public async Task Edit_MultipleMatches_RequiresReplaceAll()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("multi.txt");
        await File.WriteAllTextAsync(full, "foo\nfoo\n");

        var rejected = await h.RunAsync("edit", h.Args(
            ("path", "multi.txt"),
            ("oldString", "foo"),
            ("newString", "bar")));

        Assert.True(rejected.IsError);
        Assert.Contains("2", rejected.Output);
        Assert.Contains("replaceAll", rejected.Output);
        Assert.Equal("foo\nfoo\n", await File.ReadAllTextAsync(full));

        var replaced = await h.RunAsync("edit", h.Args(
            ("path", "multi.txt"),
            ("oldString", "foo"),
            ("newString", "bar"),
            ("replaceAll", true)));

        Assert.False(replaced.IsError);
        Assert.Equal("bar\nbar\n", await File.ReadAllTextAsync(full));
        Assert.Contains("@@ line 1 @@", replaced.Output);
        Assert.Contains("@@ line 2 @@", replaced.Output);
    }

    [Fact]
    public async Task Edit_EmptyOldStringAndMissingFile_ReturnErrors()
    {
        using var h = new ToolHarness();
        await File.WriteAllTextAsync(h.PathInCwd("e.txt"), "content");

        var empty = await h.RunAsync("edit", h.Args(
            ("path", "e.txt"),
            ("oldString", string.Empty),
            ("newString", "x")));
        Assert.True(empty.IsError);

        var missing = await h.RunAsync("edit", h.Args(
            ("path", "missing.txt"),
            ("oldString", "a"),
            ("newString", "b")));
        Assert.True(missing.IsError);
        Assert.Contains("not found", missing.Output);
    }

    [Fact]
    public async Task Edit_LongLinesInDiffAreTruncated()
    {
        using var h = new ToolHarness();
        var longLine = new string('a', 150) + "needle" + new string('b', 300);
        await File.WriteAllTextAsync(h.PathInCwd("long.txt"), longLine + "\n");

        var result = await h.RunAsync("edit", h.Args(
            ("path", "long.txt"),
            ("oldString", "needle"),
            ("newString", "replacement")));

        Assert.False(result.IsError);
        Assert.Contains("...", result.Output);
        Assert.DoesNotContain(new string('b', 200), result.Output);
        Assert.Equal(longLine.Replace("needle", "replacement") + "\n", await File.ReadAllTextAsync(h.PathInCwd("long.txt")));
    }

    [Fact]
    public async Task Edit_LegacySnakeCaseAliases_StillWork()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("legacy.txt");
        await File.WriteAllTextAsync(full, "foo\nfoo\n");

        var result = await h.RunAsync("edit", h.Args(
            ("path", "legacy.txt"),
            ("old_string", "foo"),
            ("new_string", "bar"),
            ("replace_all", true)));

        Assert.False(result.IsError);
        Assert.Equal("bar\nbar\n", await File.ReadAllTextAsync(full));
    }

    [Fact]
    public async Task Edit_CamelCaseNamesTakePrecedenceOverLegacyAliases()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("precedence.txt");
        await File.WriteAllTextAsync(full, "keep\nfoo\nfoo\n");

        var result = await h.RunAsync("edit", h.Args(
            ("path", "precedence.txt"),
            ("oldString", "foo"),
            ("old_string", "keep"),
            ("newString", "bar"),
            ("new_string", "nope"),
            ("replaceAll", true),
            ("replace_all", false)));

        Assert.False(result.IsError);
        Assert.Equal("keep\nbar\nbar\n", await File.ReadAllTextAsync(full));
    }

    [Fact]
    public async Task Edit_MissingRequiredArguments_ReportCamelCaseNames()
    {
        using var h = new ToolHarness();
        await File.WriteAllTextAsync(h.PathInCwd("req.txt"), "content");

        var missingOld = await h.RunAsync("edit", h.Args(("path", "req.txt")));
        Assert.True(missingOld.IsError);
        Assert.Contains("Missing required argument 'oldString'", missingOld.Output);

        var missingNew = await h.RunAsync("edit", h.Args(("path", "req.txt"), ("oldString", "content")));
        Assert.True(missingNew.IsError);
        Assert.Contains("Missing required argument 'newString'", missingNew.Output);
    }
}
