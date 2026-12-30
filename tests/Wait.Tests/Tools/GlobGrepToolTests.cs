using System.Text.Json;
using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class GlobGrepToolTests
{
    private static void WriteFile(string cwd, string relativePath, string content)
    {
        var full = Path.Combine(cwd, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static void BuildTree(string cwd)
    {
        WriteFile(cwd, "src/a.cs", "Alpha\nbeta\ngamma\nALPHA\nbeta2\n");
        WriteFile(cwd, "src/readme.md", "readme\n");
        WriteFile(cwd, "src/deep/b.cs", "class B {}\n");
        WriteFile(cwd, "tests/b.txt", "alpha beta\n");
        WriteFile(cwd, "tests/t.cs", "Alpha test\n");
        WriteFile(cwd, "node_modules/pkg/x.cs", "Alpha\n");
        WriteFile(cwd, "bin/x.cs", "Alpha\n");
        WriteFile(cwd, "obj/x.cs", "Alpha\n");
        WriteFile(cwd, ".git/config", "Alpha\n");
        WriteFile(cwd, ".vs/x.cs", "Alpha\n");
        WriteFile(cwd, "out/x.cs", "Alpha\n");
    }

    [Fact]
    public async Task Glob_EndToEnd_ExcludesVendorAndBuildDirectories()
    {
        using var h = new ToolHarness();
        BuildTree(h.Cwd);

        var result = await h.RunAsync("glob", h.Args(("pattern", "*.cs")));

        Assert.False(result.IsError);
        Assert.Equal("search", result.Kind);
        var lines = result.Output.Split('\n');
        Assert.Equal(new[] { "src/a.cs", "src/deep/b.cs", "tests/t.cs", "(3 matches)" }, lines);
        Assert.NotNull(result.Locations);
        Assert.Equal(3, result.Locations!.Count);
        Assert.Equal(h.PathInCwd("src/a.cs"), result.Locations[0].Path);
    }

    [Fact]
    public async Task Glob_PathArgumentAndNoMatches()
    {
        using var h = new ToolHarness();
        BuildTree(h.Cwd);
        Directory.CreateDirectory(h.PathInCwd("other"));

        var scoped = await h.RunAsync("glob", h.Args(("pattern", "*.cs"), ("path", "src")));
        Assert.False(scoped.IsError);
        Assert.Equal(new[] { "a.cs", "deep/b.cs" }, scoped.Output.Split('\n')[..^1]);

        var none = await h.RunAsync("glob", h.Args(("pattern", "*.zzz")));
        Assert.False(none.IsError);
        Assert.Equal("No files matched.", none.Output);
    }

    [Fact]
    public async Task Glob_MissingPatternOrDirectory_ReturnsError()
    {
        using var h = new ToolHarness();

        var missingPattern = await h.RunAsync("glob", h.Args());
        Assert.True(missingPattern.IsError);

        var missingDir = await h.RunAsync("glob", h.Args(("pattern", "*.cs"), ("path", "does-not-exist")));
        Assert.True(missingDir.IsError);
        Assert.Contains("does-not-exist", missingDir.Output);
    }

    [Fact]
    public async Task Grep_OutputFormatLiteralAndCaseInsensitive()
    {
        using var h = new ToolHarness();
        BuildTree(h.Cwd);

        var sensitive = await h.RunAsync("grep", h.Args(("pattern", "Alpha")));
        Assert.False(sensitive.IsError);
        Assert.Equal("search", sensitive.Kind);
        Assert.Equal(
            new[] { "src/a.cs:1: Alpha", "tests/t.cs:1: Alpha test" },
            sensitive.Output.Split('\n'));

        var insensitive = await h.RunAsync("grep", h.Args(("pattern", "alpha"), ("case_sensitive", false)));
        Assert.Equal(
            new[] { "src/a.cs:1: Alpha", "src/a.cs:4: ALPHA", "tests/b.txt:1: alpha beta", "tests/t.cs:1: Alpha test" },
            insensitive.Output.Split('\n'));
    }

    [Fact]
    public async Task Grep_RegexContextAndInclude()
    {
        using var h = new ToolHarness();
        BuildTree(h.Cwd);

        var regex = await h.RunAsync("grep", h.Args(("pattern", "^beta\\d*$"), ("regex", true)));
        Assert.False(regex.IsError);
        Assert.Equal(new[] { "src/a.cs:2: beta", "src/a.cs:5: beta2" }, regex.Output.Split('\n'));

        var context = await h.RunAsync("grep", h.Args(("pattern", "gamma"), ("context", 1)));
        Assert.Equal(
            new[] { "src/a.cs:2: beta", "src/a.cs:3: gamma", "src/a.cs:4: ALPHA" },
            context.Output.Split('\n'));

        var include = await h.RunAsync("grep", h.Args(("pattern", "alpha"), ("case_sensitive", false), ("include", "*.txt")));
        Assert.Equal(new[] { "tests/b.txt:1: alpha beta" }, include.Output.Split('\n'));

        var none = await h.RunAsync("grep", h.Args(("pattern", "nothing-matches-this")));
        Assert.False(none.IsError);
        Assert.Equal("No matches found.", none.Output);
    }

    [Fact]
    public async Task Grep_RespectsConfiguredLimit()
    {
        var config = new WaitConfig
        {
            Shell = new ShellConfig { Kind = "auto", TimeoutMs = 15000 },
            ToolOutput = new ToolOutputConfig { GrepLimit = 2 },
            Images = new ImagesConfig(),
        };
        using var h = new ToolHarness(config);
        BuildTree(h.Cwd);

        var result = await h.RunAsync("grep", h.Args(("pattern", "alpha"), ("case_sensitive", false)));

        Assert.False(result.IsError);
        Assert.Equal(2, result.Output.Split('\n').Length);
    }

    [Fact]
    public async Task Grep_InvalidArgumentsAndRegex_ReturnErrors()
    {
        using var h = new ToolHarness();
        BuildTree(h.Cwd);

        var missing = await h.RunAsync("grep", h.Args());
        Assert.True(missing.IsError);

        var empty = await h.RunAsync("grep", h.Args(("pattern", string.Empty)));
        Assert.True(empty.IsError);

        var badRegex = await h.RunAsync("grep", h.Args(("pattern", "("), ("regex", true)));
        Assert.True(badRegex.IsError);
        Assert.Contains("Grep failed", badRegex.Output);

        var badDir = await h.RunAsync("grep", h.Args(("pattern", "x"), ("path", "nope")));
        Assert.True(badDir.IsError);
    }

    [Fact]
    public void GlobAndGrep_PermissionResources()
    {
        using var h = new ToolHarness();
        Assert.True(h.Registry.TryGet("glob", out var glob));
        Assert.True(h.Registry.TryGet("grep", out var grep));
        Assert.Equal("read", glob.PermissionAction);
        Assert.Equal("read", grep.PermissionAction);

        using var onlyPattern = JsonDocument.Parse("{\"pattern\":\"*.cs\"}");
        Assert.Equal("*.cs", glob.PermissionResource(onlyPattern.RootElement, h.Cwd));
        Assert.Equal("*.cs", grep.PermissionResource(onlyPattern.RootElement, h.Cwd));

        using var withPath = JsonDocument.Parse("{\"pattern\":\"*.cs\",\"path\":\"src\"}");
        Assert.Equal("src", glob.PermissionResource(withPath.RootElement, h.Cwd));
        Assert.Equal("src", grep.PermissionResource(withPath.RootElement, h.Cwd));
    }
}
