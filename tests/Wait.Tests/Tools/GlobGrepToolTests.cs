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

        var badHidden = await h.RunAsync("glob", h.Args(("pattern", "*.cs"), ("hidden", "yes")));
        Assert.True(badHidden.IsError);

        var badLimit = await h.RunAsync("glob", h.Args(("pattern", "*.cs"), ("limit", 0)));
        Assert.True(badLimit.IsError);
    }

    [Fact]
    public async Task Glob_HiddenParameter_IncludesDotFilesAndDirectories()
    {
        using var h = new ToolHarness();
        WriteFile(h.Cwd, "src/a.cs", "x\n");
        WriteFile(h.Cwd, ".hidden/b.cs", "x\n");
        WriteFile(h.Cwd, ".env.cs", "x\n");

        var visible = await h.RunAsync("glob", h.Args(("pattern", "*.cs")));
        Assert.False(visible.IsError);
        Assert.Equal(new[] { "src/a.cs", "(1 matches)" }, visible.Output.Split('\n'));

        var hidden = await h.RunAsync("glob", h.Args(("pattern", "*.cs"), ("hidden", true)));
        Assert.False(hidden.IsError);
        Assert.Equal(
            new[] { ".env.cs", ".hidden/b.cs", "src/a.cs", "(3 matches)" },
            hidden.Output.Split('\n'));
    }

    [Fact]
    public async Task Glob_LimitTruncatesWithHint()
    {
        using var h = new ToolHarness();
        WriteFile(h.Cwd, "a.cs", "x\n");
        WriteFile(h.Cwd, "b.cs", "x\n");
        WriteFile(h.Cwd, "c.cs", "x\n");

        var limited = await h.RunAsync("glob", h.Args(("pattern", "*.cs"), ("limit", 2)));

        Assert.False(limited.IsError);
        var lines = limited.Output.Split('\n');
        Assert.Equal(new[] { "a.cs", "b.cs" }, lines[..2]);
        Assert.Contains("limit", lines[2]);
        Assert.Equal(2, limited.Locations!.Count);

        var config = new WaitConfig
        {
            Shell = new ShellConfig { Kind = "auto", TimeoutMs = 15000 },
            ToolOutput = new ToolOutputConfig { GlobLimit = 1 },
            Images = new ImagesConfig(),
        };
        using var h2 = new ToolHarness(config);
        WriteFile(h2.Cwd, "a.cs", "x\n");
        WriteFile(h2.Cwd, "b.cs", "x\n");

        var configured = await h2.RunAsync("glob", h2.Args(("pattern", "*.cs")));
        Assert.False(configured.IsError);
        Assert.Contains("limit", configured.Output);
        Assert.DoesNotContain("b.cs", configured.Output);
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

        var insensitive = await h.RunAsync("grep", h.Args(("pattern", "alpha"), ("caseSensitive", false)));
        Assert.Equal(
            new[] { "src/a.cs:1: Alpha", "src/a.cs:4: ALPHA", "tests/b.txt:1: alpha beta", "tests/t.cs:1: Alpha test" },
            insensitive.Output.Split('\n'));

        var legacy = await h.RunAsync("grep", h.Args(("pattern", "alpha"), ("case_sensitive", false)));
        Assert.Equal(
            new[] { "src/a.cs:1: Alpha", "src/a.cs:4: ALPHA", "tests/b.txt:1: alpha beta", "tests/t.cs:1: Alpha test" },
            legacy.Output.Split('\n'));
    }

    [Fact]
    public async Task Grep_RegexContextAndInclude()
    {
        using var h = new ToolHarness();
        BuildTree(h.Cwd);

        var regex = await h.RunAsync("grep", h.Args(("pattern", "^beta\\d*$")));
        Assert.False(regex.IsError);
        Assert.Equal(new[] { "src/a.cs:2: beta", "src/a.cs:5: beta2" }, regex.Output.Split('\n'));

        var context = await h.RunAsync("grep", h.Args(("pattern", "gamma"), ("context", 1)));
        Assert.Equal(
            new[] { "src/a.cs:2: beta", "src/a.cs:3: gamma", "src/a.cs:4: ALPHA" },
            context.Output.Split('\n'));

        var include = await h.RunAsync("grep", h.Args(("pattern", "alpha"), ("caseSensitive", false), ("include", "*.txt")));
        Assert.Equal(new[] { "tests/b.txt:1: alpha beta" }, include.Output.Split('\n'));

        var none = await h.RunAsync("grep", h.Args(("pattern", "nothing-matches-this")));
        Assert.False(none.IsError);
        Assert.Equal("No matches found.", none.Output);
    }

    [Fact]
    public async Task Grep_LiteralVsRegexAndLegacyRegexAlias()
    {
        using var h = new ToolHarness();
        WriteFile(h.Cwd, "dot.txt", "a.b\naxb\n");

        // New default is regex mode (literal=false): "a.b" matches both.
        var regexDefault = await h.RunAsync("grep", h.Args(("pattern", "a.b")));
        Assert.False(regexDefault.IsError);
        Assert.Equal(new[] { "dot.txt:1: a.b", "dot.txt:2: axb" }, regexDefault.Output.Split('\n'));

        var literal = await h.RunAsync("grep", h.Args(("pattern", "a.b"), ("literal", true)));
        Assert.False(literal.IsError);
        Assert.Equal(new[] { "dot.txt:1: a.b" }, literal.Output.Split('\n'));

        // Legacy 'regex' is the inverse of 'literal'.
        var legacyFalse = await h.RunAsync("grep", h.Args(("pattern", "a.b"), ("regex", false)));
        Assert.Equal(new[] { "dot.txt:1: a.b" }, legacyFalse.Output.Split('\n'));

        var legacyTrue = await h.RunAsync("grep", h.Args(("pattern", "a.b"), ("regex", true)));
        Assert.Equal(new[] { "dot.txt:1: a.b", "dot.txt:2: axb" }, legacyTrue.Output.Split('\n'));

        // New name wins over legacy alias.
        var precedence = await h.RunAsync("grep", h.Args(("pattern", "a.b"), ("literal", true), ("regex", true)));
        Assert.Equal(new[] { "dot.txt:1: a.b" }, precedence.Output.Split('\n'));
    }

    [Fact]
    public async Task Grep_RespectsConfiguredLimitAndTruncationHint()
    {
        var config = new WaitConfig
        {
            Shell = new ShellConfig { Kind = "auto", TimeoutMs = 15000 },
            ToolOutput = new ToolOutputConfig { GrepLimit = 2 },
            Images = new ImagesConfig(),
        };
        using var h = new ToolHarness(config);
        BuildTree(h.Cwd);

        var result = await h.RunAsync("grep", h.Args(("pattern", "alpha"), ("caseSensitive", false)));

        Assert.False(result.IsError);
        var lines = result.Output.Split('\n');
        Assert.Equal(new[] { "src/a.cs:1: Alpha", "src/a.cs:4: ALPHA" }, lines[..2]);
        Assert.Contains("limit", lines[2]);
    }

    [Fact]
    public async Task Grep_DefaultLimitIs100AndExplicitLimitTruncates()
    {
        using var h = new ToolHarness();
        WriteFile(h.Cwd, "many.txt", string.Join('\n', Enumerable.Range(1, 105).Select(i => $"hit {i}")) + "\n");

        var defaulted = await h.RunAsync("grep", h.Args(("pattern", "hit")));
        Assert.False(defaulted.IsError);
        var defaultLines = defaulted.Output.Split('\n');
        Assert.Equal(101, defaultLines.Length);
        Assert.Equal("many.txt:1: hit 1", defaultLines[0]);
        Assert.Equal("many.txt:100: hit 100", defaultLines[99]);
        Assert.Contains("limit", defaultLines[100]);

        var explicitLimit = await h.RunAsync("grep", h.Args(("pattern", "hit"), ("limit", 2)));
        Assert.False(explicitLimit.IsError);
        var explicitLines = explicitLimit.Output.Split('\n');
        Assert.Equal(3, explicitLines.Length);
        Assert.Equal("many.txt:1: hit 1", explicitLines[0]);
        Assert.Equal("many.txt:2: hit 2", explicitLines[1]);
        Assert.Contains("limit", explicitLines[2]);

        var badLimit = await h.RunAsync("grep", h.Args(("pattern", "hit"), ("limit", 0)));
        Assert.True(badLimit.IsError);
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

        var badRegex = await h.RunAsync("grep", h.Args(("pattern", "(")));
        Assert.True(badRegex.IsError);
        Assert.Contains("Grep failed", badRegex.Output);

        var badLiteralType = await h.RunAsync("grep", h.Args(("pattern", "x"), ("literal", "true")));
        Assert.True(badLiteralType.IsError);

        var badDir = await h.RunAsync("grep", h.Args(("pattern", "x"), ("path", "nope")));
        Assert.True(badDir.IsError);
    }

    [Fact]
    public async Task Grep_SingleFilePath_IsSupported()
    {
        using var h = new ToolHarness();
        WriteFile(h.Cwd, "src/one.cs", "alpha\nbeta\n");

        var result = await h.RunAsync("grep", h.Args(("pattern", "beta"), ("path", "src/one.cs")));

        Assert.False(result.IsError, result.Output);
        Assert.Contains("src/one.cs:2: beta", result.Output);
    }

    [Fact]
    public void GlobGrep_ExternalPath_RequiresExternalDirectoryCheck()
    {
        using var h = new ToolHarness();
        var outside = Path.Combine(Path.GetDirectoryName(h.Cwd)!, "outside");
        Directory.CreateDirectory(outside);
        var engine = new Wait.Cli.Config.PermissionEngine(
        [
            new Wait.Cli.Config.PermissionRule("*", "*", Wait.Cli.Config.PermissionEffect.Allow),
            new Wait.Cli.Config.PermissionRule("external_directory", "*", Wait.Cli.Config.PermissionEffect.Deny),
        ]);

        Assert.Equal(
            Wait.Cli.Config.PermissionEffect.Allow,
            engine.CheckExternalDirectory(Path.Combine(h.Cwd, "src"), h.Cwd));
        Assert.Equal(
            Wait.Cli.Config.PermissionEffect.Deny,
            engine.CheckExternalDirectory(outside, h.Cwd));
    }

    [Fact]
    public void GlobAndGrep_PermissionResources()
    {
        using var h = new ToolHarness();
        Assert.True(h.Registry.TryGet("glob", out var glob));
        Assert.True(h.Registry.TryGet("grep", out var grep));
        Assert.Equal("glob", glob.PermissionAction);
        Assert.Equal("grep", grep.PermissionAction);

        using var onlyPattern = JsonDocument.Parse("{\"pattern\":\"*.cs\"}");
        Assert.Equal("*.cs", glob.PermissionResource(onlyPattern.RootElement, h.Cwd));
        Assert.Equal("*.cs", grep.PermissionResource(onlyPattern.RootElement, h.Cwd));

        // OpenCode semantics: the resource is the pattern, not the search path.
        using var withPath = JsonDocument.Parse("{\"pattern\":\"*.cs\",\"path\":\"src\"}");
        Assert.Equal("*.cs", glob.PermissionResource(withPath.RootElement, h.Cwd));
        Assert.Equal("*.cs", grep.PermissionResource(withPath.RootElement, h.Cwd));
    }
}
