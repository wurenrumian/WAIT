using Wait.Cli.Config;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SystemPromptSourcesTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _home;
    private readonly string _cwd;

    public SystemPromptSourcesTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "w8-sources-" + Guid.NewGuid().ToString("N"));
        _home = Path.Combine(_tempRoot, "home");
        _cwd = Path.Combine(_home, "proj");
        Directory.CreateDirectory(_cwd);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort clean-up.
        }
    }

    private static ShellPlan Shell(string kind) => new(kind, kind, [], 120000);

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    private PromptSources Discover(WaitConfig? config = null, Action<string>? onWarning = null) =>
        SystemPromptSources.Discover(config ?? new WaitConfig(), _cwd, _home, onWarning);

    [Fact]
    public void Discover_ExpandsAtImportsAndSkipsCodeFencesAndInlineCode()
    {
        Directory.CreateDirectory(Path.Combine(_cwd, "docs"));
        File.WriteAllText(Path.Combine(_cwd, "docs", "rules.md"), "Imported rules\n@nested.md");
        File.WriteAllText(Path.Combine(_cwd, "docs", "nested.md"), "Nested rules");
        File.WriteAllText(
            Path.Combine(_cwd, "AGENTS.md"),
            """
            Intro
            @docs/rules.md
            `@docs/missing.md`
            ```
            @docs/missing.md
            ```
            @docs/missing.md.
            """);

        var sources = Discover();

        var file = Assert.Single(sources.ContextFiles);
        Assert.Equal("AGENTS.md", file.Path);
        Assert.Contains("Imported rules", file.Content);
        Assert.Contains("Nested rules", file.Content);
        Assert.Equal(3, CountOccurrences(file.Content, "@docs/missing.md"));
        Assert.DoesNotContain("Imported rules\n@nested.md", file.Content);
    }

    [Fact]
    public void Discover_AtImportsStopOnCycles()
    {
        File.WriteAllText(Path.Combine(_cwd, "a.md"), "A body\n@b.md");
        File.WriteAllText(Path.Combine(_cwd, "b.md"), "B body\n@a.md");
        File.WriteAllText(Path.Combine(_cwd, "AGENTS.md"), "@a.md");

        var sources = Discover();

        var file = Assert.Single(sources.ContextFiles);
        Assert.Contains("A body", file.Content);
        Assert.Contains("B body", file.Content);
        Assert.Contains("@a.md", file.Content);
    }

    [Fact]
    public void Discover_InstructionContainmentDropsEarlierContainedFile()
    {
        var parent = Path.Combine(_home, "proj");
        var child = Path.Combine(parent, "sub");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(parent, "AGENTS.md"), "One\nTwo");
        File.WriteAllText(Path.Combine(child, "AGENTS.md"), "Zero\nOne\nTwo\nThree");

        var sources = SystemPromptSources.Discover(new WaitConfig(), child, _home);

        var file = Assert.Single(sources.ContextFiles);
        Assert.Equal("AGENTS.md", file.Path);
        Assert.Contains("Zero", file.Content);
    }

    [Fact]
    public void Discover_UntrustedProject_SkipsProjectInstructionsAndOverrides_ButKeepsUser()
    {
        var configDir = Path.Combine(_home, ".config", "wait");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(Path.Combine(_cwd, ".wait"));
        File.WriteAllText(Path.Combine(configDir, "AGENTS.md"), "User global rule");
        File.WriteAllText(Path.Combine(_cwd, "AGENTS.md"), "Project rule");
        File.WriteAllText(Path.Combine(_cwd, ".wait", "SYSTEM.md"), "Project literal");

        var sources = SystemPromptSources.Discover(
            new WaitConfig(),
            _cwd,
            _home,
            untrustedProject: true);

        var file = Assert.Single(sources.ContextFiles);
        Assert.Contains("User global rule", file.Content);
        Assert.Null(sources.LiteralSystemPrompt);
        Assert.Null(sources.AppendPrompt);
    }

    [Fact]
    public void Discover_OverridePrecedenceIsProjectLiteralThenProjectTemplateThenUser()
    {
        var configDir = Path.Combine(_home, ".config", "wait");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(Path.Combine(_cwd, ".wait"));
        File.WriteAllText(Path.Combine(configDir, "SYSTEM.md"), "User literal");
        File.WriteAllText(Path.Combine(_cwd, ".wait", "SYSTEM_TEMPLATE.md"), "Project template {{ cwd }}");

        var template = Discover();
        Assert.Null(template.LiteralSystemPrompt);
        Assert.Equal("Project template {{ cwd }}", template.TemplateSystemPrompt);

        File.WriteAllText(Path.Combine(_cwd, ".wait", "SYSTEM.md"), "Project literal");
        var literal = Discover();
        Assert.Equal("Project literal", literal.LiteralSystemPrompt);
        Assert.Null(literal.TemplateSystemPrompt);

        File.Delete(Path.Combine(_cwd, ".wait", "SYSTEM.md"));
        File.Delete(Path.Combine(_cwd, ".wait", "SYSTEM_TEMPLATE.md"));
        var user = Discover();
        Assert.Equal("User literal", user.LiteralSystemPrompt);
        Assert.Null(user.TemplateSystemPrompt);
    }

    [Fact]
    public void Discover_OverrideWalksUpToNearestConfigDir()
    {
        var nested = Path.Combine(_cwd, "src", "app");
        Directory.CreateDirectory(Path.Combine(_cwd, ".wait"));
        Directory.CreateDirectory(Path.Combine(nested, ".wait"));
        File.WriteAllText(Path.Combine(_cwd, ".wait", "SYSTEM.md"), "Root literal");
        File.WriteAllText(Path.Combine(nested, ".wait", "SYSTEM.md"), "Nested literal");

        var sources = SystemPromptSources.Discover(new WaitConfig(), nested, _home);
        Assert.Equal("Nested literal", sources.LiteralSystemPrompt);

        File.Delete(Path.Combine(nested, ".wait", "SYSTEM.md"));
        var inherited = SystemPromptSources.Discover(new WaitConfig(), nested, _home);
        Assert.Equal("Root literal", inherited.LiteralSystemPrompt);
    }

    [Fact]
    public void Discover_AppendSystemPrefersProjectAndExpandsImports()
    {
        var configDir = Path.Combine(_home, ".config", "wait");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "APPEND_SYSTEM.md"), "User append");
        Directory.CreateDirectory(Path.Combine(_cwd, ".wait"));
        File.WriteAllText(Path.Combine(_cwd, ".wait", "APPEND_SYSTEM.md"), "Project append\n@extra.md");
        File.WriteAllText(Path.Combine(_cwd, ".wait", "extra.md"), "Extra appended");

        var project = Discover();
        Assert.Equal("Project append\nExtra appended", project.AppendPrompt);

        File.Delete(Path.Combine(_cwd, ".wait", "APPEND_SYSTEM.md"));
        var user = Discover();
        Assert.Equal("User append", user.AppendPrompt);
    }

    [Fact]
    public void Build_SystemTemplateOverrideRendersAndInvalidTemplateFallsBackWithWarning()
    {
        var waitDir = Path.Combine(_cwd, ".wait");
        Directory.CreateDirectory(waitDir);
        var templatePath = Path.Combine(waitDir, "SYSTEM_TEMPLATE.md");
        File.WriteAllText(templatePath, "Custom base for {{ cwd }}.\n{% if \"read\" in tools %}HAS READ{% endif %}");

        var warnings = new List<string>();
        var rendered = SystemPromptBuilder.Build(
            new WaitConfig(),
            _cwd,
            Shell("pwsh"),
            [],
            [],
            onWarning: warnings.Add,
            userHome: _home);
        Assert.StartsWith("Custom base for " + _cwd, rendered, StringComparison.Ordinal);
        Assert.Contains("HAS READ", rendered);
        Assert.DoesNotContain("You are WAIT (w8)", rendered);
        Assert.Contains("<project-context>", rendered);
        Assert.Empty(warnings);

        File.WriteAllText(templatePath, "{% if %}broken{% endif %}");
        var invalidWarnings = new List<string>();
        var fallback = SystemPromptBuilder.Build(
            new WaitConfig(),
            _cwd,
            Shell("pwsh"),
            [],
            [],
            onWarning: invalidWarnings.Add,
            userHome: _home);
        Assert.StartsWith("You are WAIT (w8)", fallback, StringComparison.Ordinal);
        Assert.Contains(invalidWarnings, w => w.Contains("system prompt template failed", StringComparison.Ordinal));

        File.WriteAllText(templatePath, "{% if \"missing_tool\" in tools %}ONLY{% endif %}");
        var emptyWarnings = new List<string>();
        var emptyFallback = SystemPromptBuilder.Build(
            new WaitConfig(),
            _cwd,
            Shell("pwsh"),
            [],
            [],
            onWarning: emptyWarnings.Add,
            userHome: _home);
        Assert.StartsWith("You are WAIT (w8)", emptyFallback, StringComparison.Ordinal);
        Assert.Contains(emptyWarnings, w => w.Contains("rendered empty", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_SystemMdLiteralAndAppendFeedCustomPromptAndProjectContext()
    {
        var waitDir = Path.Combine(_cwd, ".wait");
        Directory.CreateDirectory(waitDir);
        File.WriteAllText(Path.Combine(waitDir, "extra.md"), "Extra rule");
        File.WriteAllText(Path.Combine(waitDir, "SYSTEM.md"), "Literal custom\n@extra.md");
        File.WriteAllText(Path.Combine(waitDir, "APPEND_SYSTEM.md"), "Always obey the append.");

        var prompt = SystemPromptBuilder.Build(
            new WaitConfig(),
            _cwd,
            Shell("cmd"),
            [],
            [],
            userHome: _home);

        Assert.StartsWith("Literal custom\nExtra rule", prompt, StringComparison.Ordinal);
        Assert.Contains("## User Instructions", prompt);
        Assert.Contains("Always obey the append.", prompt);
        Assert.Contains("<project-context>", prompt);
        Assert.DoesNotContain("You are WAIT (w8)", prompt);
    }
}
