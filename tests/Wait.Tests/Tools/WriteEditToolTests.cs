using System.Text;
using System.Text.Json;
using Wait.Cli.Tools;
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

    private static ToolInvocation PlannedInvocation(ToolHarness h, JsonElement args, IToolPlan plan) => new()
    {
        CallId = "call-plan",
        Arguments = args,
        SessionId = "session-1",
        Cwd = h.Cwd,
        LogsDirectory = h.LogsDirectory,
        Plan = plan,
    };

    [Fact]
    public async Task Edit_PreservesEncodingBomAndNewlineConventions()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("encoded.txt");

        // UTF-8 without BOM, CRLF, no trailing newline.
        await File.WriteAllBytesAsync(full, Encoding.UTF8.GetBytes("line1\r\nfoo"));
        var utf8 = await h.RunAsync("edit", h.Args(("path", "encoded.txt"), ("oldString", "foo"), ("newString", "bar")));
        Assert.False(utf8.IsError, utf8.Output);
        Assert.Equal(Encoding.UTF8.GetBytes("line1\r\nbar"), await File.ReadAllBytesAsync(full));

        // UTF-8 with BOM keeps the BOM.
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        await File.WriteAllBytesAsync(full, bom.Concat(Encoding.UTF8.GetBytes("a\r\nfoo\r\n")).ToArray());
        var withBom = await h.RunAsync("edit", h.Args(("path", "encoded.txt"), ("oldString", "foo"), ("newString", "bar")));
        Assert.False(withBom.IsError, withBom.Output);
        Assert.Equal(
            bom.Concat(Encoding.UTF8.GetBytes("a\r\nbar\r\n")).ToArray(),
            await File.ReadAllBytesAsync(full));

        // UTF-16 LE with BOM keeps encoding, BOM and line endings.
        var utf16Bom = new byte[] { 0xFF, 0xFE };
        await File.WriteAllBytesAsync(full, utf16Bom.Concat(Encoding.Unicode.GetBytes("x=foo\r\ny")).ToArray());
        var utf16 = await h.RunAsync("edit", h.Args(("path", "encoded.txt"), ("oldString", "foo"), ("newString", "bar")));
        Assert.False(utf16.IsError, utf16.Output);
        Assert.Equal(
            utf16Bom.Concat(Encoding.Unicode.GetBytes("x=bar\r\ny")).ToArray(),
            await File.ReadAllBytesAsync(full));
    }

    [Fact]
    public async Task Edit_InvalidUtf8_IsRejectedWithoutChangingBytes()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("binary.txt");
        var invalid = new byte[] { 0x66, 0x6F, 0xFF, 0x6F };
        await File.WriteAllBytesAsync(full, invalid);

        var result = await h.RunAsync("edit", h.Args(
            ("path", "binary.txt"),
            ("oldString", "o"),
            ("newString", "x")));

        Assert.True(result.IsError);
        Assert.Contains("not valid UTF-8", result.Output);
        Assert.Equal(invalid, await File.ReadAllBytesAsync(full));
    }

    [Fact]
    public async Task Edit_FileChangedAfterPreview_ReturnsFileChangedAndPreservesNewContent()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("race.txt");
        await File.WriteAllTextAsync(full, "alpha\nfoo\n");
        Assert.True(h.Registry.TryGet("edit", out var tool));
        var planned = Assert.IsAssignableFrom<IPlannedTool>(tool);
        var args = JsonDocument.Parse("""{"path":"race.txt","oldString":"foo","newString":"bar"}""").RootElement.Clone();

        var plan = planned.PreparePlan(args, h.Cwd);
        Assert.NotNull(plan);
        Assert.Single(plan!.Diffs!);
        Assert.Equal("alpha\nbar\n", plan.Diffs![0].NewText);

        // Same-length external modification after the preview.
        await File.WriteAllTextAsync(full, "alpha\nFOO\n");
        var result = await tool.ExecuteAsync(PlannedInvocation(h, args, plan), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("file_changed", result.Output);
        Assert.Equal("alpha\nFOO\n", await File.ReadAllTextAsync(full));
    }

    [Fact]
    public async Task Edit_DeletedAndRecreatedAfterPreview_ReturnsFileChanged()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("recreated.txt");
        await File.WriteAllTextAsync(full, "one\n");
        Assert.True(h.Registry.TryGet("edit", out var tool));
        var planned = Assert.IsAssignableFrom<IPlannedTool>(tool);
        var args = JsonDocument.Parse("""{"path":"recreated.txt","oldString":"one","newString":"two"}""").RootElement.Clone();
        var plan = planned.PreparePlan(args, h.Cwd);
        Assert.NotNull(plan);

        File.Delete(full);
        await File.WriteAllTextAsync(full, "three\n");
        var result = await tool.ExecuteAsync(PlannedInvocation(h, args, plan!), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("file_changed", result.Output);
        Assert.Equal("three\n", await File.ReadAllTextAsync(full));
    }

    [Fact]
    public async Task Write_NewFileCreatedAfterPreview_ReturnsFileChanged()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("created-later.txt");
        Assert.True(h.Registry.TryGet("write", out var tool));
        var planned = Assert.IsAssignableFrom<IPlannedTool>(tool);
        var args = JsonDocument.Parse("""{"path":"created-later.txt","content":"planned"}""").RootElement.Clone();
        var plan = planned.PreparePlan(args, h.Cwd);
        Assert.NotNull(plan);

        await File.WriteAllTextAsync(full, "someone else");
        var result = await tool.ExecuteAsync(PlannedInvocation(h, args, plan!), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("file_changed", result.Output);
        Assert.Equal("someone else", await File.ReadAllTextAsync(full));
    }

    [Fact]
    public async Task TwoPreviewsOfSameFile_FirstCommitWinsSecondReturnsFileChanged()
    {
        using var h = new ToolHarness();
        var full = h.PathInCwd("shared.txt");
        await File.WriteAllTextAsync(full, "alpha\nshared\n");
        Assert.True(h.Registry.TryGet("edit", out var tool));
        var planned = Assert.IsAssignableFrom<IPlannedTool>(tool);
        var argsA = JsonDocument.Parse("""{"path":"shared.txt","oldString":"shared","newString":"first"}""").RootElement.Clone();
        var argsB = JsonDocument.Parse("""{"path":"shared.txt","oldString":"shared","newString":"second"}""").RootElement.Clone();
        var planA = planned.PreparePlan(argsA, h.Cwd);
        var planB = planned.PreparePlan(argsB, h.Cwd);
        Assert.NotNull(planA);
        Assert.NotNull(planB);

        var first = await tool.ExecuteAsync(PlannedInvocation(h, argsA, planA!), CancellationToken.None);
        Assert.False(first.IsError, first.Output);

        var second = await tool.ExecuteAsync(PlannedInvocation(h, argsB, planB!), CancellationToken.None);
        Assert.True(second.IsError);
        Assert.Contains("file_changed", second.Output);
        Assert.Equal("alpha\nfirst\n", await File.ReadAllTextAsync(full));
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
