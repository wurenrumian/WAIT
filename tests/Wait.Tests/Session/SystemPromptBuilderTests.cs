using Wait.Cli.Config;
using Wait.Cli.Session;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SystemPromptBuilderTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _home;

    public SystemPromptBuilderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "w8-prompt-" + Guid.NewGuid().ToString("N"));
        _home = Path.Combine(_tempRoot, "home");
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_home);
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

    [Fact]
    public void Build_RendersBundledPromptThenProjectContextWithRuntimeSections()
    {
        var cwd = Path.Combine(_tempRoot, "project");
        Directory.CreateDirectory(cwd);
        File.WriteAllText(Path.Combine(cwd, "AGENTS.md"), "Project rules body");
        var skills = new List<SkillInfo>
        {
            new("alpha", "Alpha skill", Path.Combine(_tempRoot, "alpha"), Path.Combine(_tempRoot, "alpha", "SKILL.md")),
        };
        var commands = new List<CommandInfo>
        {
            new("review", "Review code", "review.md"),
        };

        var prompt = SystemPromptBuilder.Build(
            new WaitConfig(),
            cwd,
            Shell("git-bash"),
            skills,
            new List<string> { "magpie", "github" },
            commands,
            tools: ["read", "write", "edit", "glob", "grep", "shell", "mcp_search", "code_execute"],
            userHome: _home);

        Assert.StartsWith("You are WAIT (w8), a coding agent", prompt, StringComparison.Ordinal);
        Assert.Contains("# Engineering", prompt);
        Assert.Contains("⁂ Runtime", prompt);
        Assert.Contains("# Skills", prompt);
        Assert.Contains("Matching skill → MUST read skill://<name> first.", prompt);
        Assert.Contains("- alpha: Alpha skill", prompt);
        Assert.Contains("# MCP servers", prompt);
        Assert.Contains("- magpie", prompt);
        Assert.Contains("mcp_search", prompt);
        Assert.Contains("# Commands", prompt);
        Assert.Contains("- /review: Review code", prompt);
        Assert.Contains("# Tool Policy", prompt);
        Assert.Contains("local://<N>.log", prompt);
        Assert.Contains("path: \"local://<N>.log\"", prompt);
        Assert.Contains("one-shot", prompt);
        Assert.Contains("2000 lines", prompt);
        Assert.Contains("offset`/`limit", prompt);

        Assert.Contains("<project-context>", prompt);
        Assert.Contains("- CWD: " + cwd, prompt);
        Assert.Contains("- Shell: git-bash (POSIX shell syntax)", prompt);
        Assert.Contains("<repo-rules>", prompt);
        Assert.Contains("<file path=\"AGENTS.md\">\nProject rules body\n</file>", prompt);

        var baseIndex = prompt.IndexOf("You are WAIT", StringComparison.Ordinal);
        var skillsIndex = prompt.IndexOf("# Skills", StringComparison.Ordinal);
        var mcpIndex = prompt.IndexOf("# MCP servers", StringComparison.Ordinal);
        var commandsIndex = prompt.IndexOf("# Commands", StringComparison.Ordinal);
        var contextIndex = prompt.IndexOf("<project-context>", StringComparison.Ordinal);
        var rulesIndex = prompt.IndexOf("<repo-rules>", StringComparison.Ordinal);
        Assert.True(baseIndex >= 0 && baseIndex < skillsIndex);
        Assert.True(skillsIndex < mcpIndex);
        Assert.True(mcpIndex < commandsIndex);
        Assert.True(commandsIndex < contextIndex);
        Assert.True(contextIndex < rulesIndex);

        Assert.Equal(prompt.Trim(), prompt);
        Assert.DoesNotContain("\n\n\n", prompt);
        Assert.Equal(
            prompt,
            SystemPromptBuilder.Build(
                new WaitConfig(),
                cwd,
                Shell("git-bash"),
                skills,
                new List<string> { "magpie", "github" },
                commands,
                tools: ["read", "write", "edit", "glob", "grep", "shell", "mcp_search", "code_execute"],
                userHome: _home));
    }

    [Theory]
    [InlineData("git-bash", "POSIX shell syntax")]
    [InlineData("cmd", "cmd.exe syntax")]
    [InlineData("pwsh", "PowerShell syntax")]
    [InlineData("powershell", "PowerShell syntax")]
    public void Build_DescribesCurrentShellKind(string kind, string expectedSyntax)
    {
        var prompt = SystemPromptBuilder.Build(
            new WaitConfig(),
            _tempRoot,
            Shell(kind),
            [],
            [],
            userHome: _home);

        Assert.Contains($"Shell: {kind} ({expectedSyntax})", prompt);
        Assert.Contains(expectedSyntax, prompt);
        Assert.Contains("do not assume any other shell is available", prompt);
    }

    [Fact]
    public void Build_ReadsAllAncestorAgentsFilesFarToNearWithLocalConfigFile()
    {
        var repo = Path.Combine(_tempRoot, "repo");
        var cwd = Path.Combine(repo, "pkg");
        Directory.CreateDirectory(Path.Combine(repo, ".wait"));
        Directory.CreateDirectory(Path.Combine(cwd, ".wait"));
        File.WriteAllText(Path.Combine(repo, "AGENTS.md"), "Root agents text");
        File.WriteAllText(Path.Combine(cwd, "AGENTS.md"), "Cwd agents text");
        File.WriteAllText(Path.Combine(cwd, "WAIT.md"), "Cwd wait text");
        File.WriteAllText(Path.Combine(cwd, ".wait", "AGENTS.md"), "Config agents text");

        var prompt = SystemPromptBuilder.Build(new WaitConfig(), cwd, Shell("pwsh"), [], [], userHome: _home);

        Assert.Contains("<file path=\"../AGENTS.md\">\nRoot agents text\n</file>", prompt);
        Assert.Contains("<file path=\"AGENTS.md\">\nCwd agents text\n</file>", prompt);
        Assert.Contains("<file path=\"WAIT.md\">\nCwd wait text\n</file>", prompt);
        Assert.Contains("<file path=\".wait/AGENTS.md\">\nConfig agents text\n</file>", prompt);

        var rootIndex = prompt.IndexOf("Root agents text", StringComparison.Ordinal);
        var agentsIndex = prompt.IndexOf("Cwd agents text", StringComparison.Ordinal);
        var waitIndex = prompt.IndexOf("Cwd wait text", StringComparison.Ordinal);
        var configIndex = prompt.IndexOf("Config agents text", StringComparison.Ordinal);
        Assert.True(rootIndex < agentsIndex);
        Assert.True(agentsIndex < waitIndex);
        Assert.True(waitIndex < configIndex);
    }

    [Fact]
    public void Build_IncludesUserGlobalAgentsFileBeforeProjectFiles()
    {
        var configDir = Path.Combine(_home, ".config", "wait");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "AGENTS.md"), "Global agents text");
        var cwd = Path.Combine(_tempRoot, "proj");
        Directory.CreateDirectory(cwd);
        File.WriteAllText(Path.Combine(cwd, "AGENTS.md"), "Local agents text");

        var prompt = SystemPromptBuilder.Build(new WaitConfig(), cwd, Shell("pwsh"), [], [], userHome: _home);

        Assert.Contains("<file path=\"~/.config/wait/AGENTS.md\">\nGlobal agents text\n</file>", prompt);
        var globalIndex = prompt.IndexOf("Global agents text", StringComparison.Ordinal);
        var localIndex = prompt.IndexOf("Local agents text", StringComparison.Ordinal);
        Assert.True(globalIndex >= 0 && globalIndex < localIndex);
    }

    [Fact]
    public void Build_ExpandsInstructionGlobsInOrderAndDeduplicates()
    {
        var cwd = Path.Combine(_tempRoot, "proj");
        Directory.CreateDirectory(Path.Combine(cwd, "docs", "nested"));
        File.WriteAllText(Path.Combine(cwd, "AGENTS.md"), "Agents block");
        File.WriteAllText(Path.Combine(cwd, "docs", "guide.md"), "Guide block");
        File.WriteAllText(Path.Combine(cwd, "docs", "notes.txt"), "Notes block");
        File.WriteAllText(Path.Combine(cwd, "docs", "nested", "deep.md"), "Deep block");
        File.WriteAllText(Path.Combine(cwd, "docs", "ignored.png"), "Png block");

        var config = new WaitConfig
        {
            Instructions = new List<string>
            {
                "docs/**/*.md",
                "docs/guide.md",
                "docs/*.txt",
                "missing/*.md",
            },
        };

        var prompt = SystemPromptBuilder.Build(config, cwd, Shell("cmd"), [], [], userHome: _home);

        Assert.Contains("Agents block", prompt);
        Assert.Contains("Guide block", prompt);
        Assert.Contains("Deep block", prompt);
        Assert.Contains("Notes block", prompt);
        Assert.DoesNotContain("Png block", prompt);
        Assert.DoesNotContain("ignored.png", prompt);

        var agentsIndex = prompt.IndexOf("Agents block", StringComparison.Ordinal);
        var guideIndex = prompt.IndexOf("Guide block", StringComparison.Ordinal);
        var deepIndex = prompt.IndexOf("Deep block", StringComparison.Ordinal);
        var notesIndex = prompt.IndexOf("Notes block", StringComparison.Ordinal);

        Assert.True(agentsIndex < guideIndex);
        Assert.True(guideIndex < deepIndex);
        Assert.True(deepIndex < notesIndex);

        // guide.md matched by both the glob and the explicit path, but is included once.
        var firstGuide = prompt.IndexOf("Guide block", StringComparison.Ordinal);
        Assert.Equal(-1, prompt.IndexOf("Guide block", firstGuide + 1, StringComparison.Ordinal));
        Assert.Contains("<file path=\"docs/guide.md\">", prompt);
        Assert.Contains("<file path=\"docs/nested/deep.md\">", prompt);
        Assert.Contains("<file path=\"docs/notes.txt\">", prompt);
    }

    [Fact]
    public void Build_AgentSystemReplacesBasePromptViaCustomTemplate()
    {
        var config = new WaitConfig
        {
            DefaultAgent = "plan",
            Agents = new Dictionary<string, AgentConfig>
            {
                ["build"] = new() { System = "Build system" },
                ["plan"] = new() { System = "Plan system" },
                ["empty"] = new() { System = "   " },
            },
        };
        var skills = new List<SkillInfo>
        {
            new("alpha", "Alpha skill", Path.Combine(_tempRoot, "alpha"), Path.Combine(_tempRoot, "alpha", "SKILL.md")),
        };

        var planned = SystemPromptBuilder.Build(config, _tempRoot, Shell("pwsh"), skills, [], userHome: _home);
        Assert.StartsWith("Plan system", planned, StringComparison.Ordinal);
        Assert.DoesNotContain("Build system", planned);
        Assert.DoesNotContain("⁂ Tool Policy", planned);
        Assert.Contains("<skill name=\"alpha\">", planned);
        Assert.Contains("<project-context>", planned);

        config.DefaultAgent = null;
        var defaulted = SystemPromptBuilder.Build(config, _tempRoot, Shell("pwsh"), skills, [], userHome: _home);
        Assert.StartsWith("Build system", defaulted, StringComparison.Ordinal);
        Assert.DoesNotContain("Plan system", defaulted);

        config.DefaultAgent = "empty";
        var empty = SystemPromptBuilder.Build(config, _tempRoot, Shell("pwsh"), skills, [], userHome: _home);
        Assert.StartsWith("You are WAIT (w8)", empty, StringComparison.Ordinal);
        Assert.DoesNotContain("Build system", empty);
    }

    [Fact]
    public void Build_SkillsListOnlyMetadataAndSkipsEmptySections()
    {
        const string bodyMarker = "SECRET_SKILL_BODY_MARKER";
        var skillDir = Path.Combine(_tempRoot, "huge-skill");
        Directory.CreateDirectory(skillDir);
        var skillFile = Path.Combine(skillDir, "SKILL.md");
        File.WriteAllText(skillFile, "---\nname: huge\ndescription: Huge skill summary\n---\n" + bodyMarker + new string('x', 200_000));

        var skills = new List<SkillInfo>
        {
            new("huge", "Huge skill summary", skillDir, skillFile),
        };

        var prompt = SystemPromptBuilder.Build(new WaitConfig(), _tempRoot, Shell("pwsh"), skills, [], userHome: _home);

        Assert.Contains("- huge: Huge skill summary", prompt);
        Assert.DoesNotContain(bodyMarker, prompt);
        Assert.Contains("# Skills", prompt);
        Assert.DoesNotContain("# MCP servers", prompt);
        Assert.DoesNotContain("# Commands", prompt);

        var minimal = SystemPromptBuilder.Build(new WaitConfig(), _tempRoot, Shell("pwsh"), [], [], [], userHome: _home);
        Assert.DoesNotContain("# Skills", minimal);
        Assert.DoesNotContain("# MCP servers", minimal);
        Assert.DoesNotContain("# Commands", minimal);
        Assert.DoesNotContain("\n\n\n", minimal);
        Assert.Equal(minimal.Trim(), minimal);
    }

    [Fact]
    public void Build_DeferredMcpTools_PointsToMcpSearchAndCodeExecute()
    {
        var prompt = SystemPromptBuilder.Build(
            new WaitConfig(),
            _tempRoot,
            Shell("pwsh"),
            [],
            new List<string> { "magpie" },
            tools: ["read", "mcp_search", "code_execute"],
            userHome: _home,
            mcpDeferred: true);

        Assert.Contains("- magpie", prompt);
        Assert.Contains("mcp_search", prompt);
        Assert.Contains("code_execute", prompt);
        Assert.Contains("reachable only that way", prompt);
        Assert.DoesNotContain("callable directly as", prompt);
    }
}
