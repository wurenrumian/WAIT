using Wait.Cli.Config;
using Wait.Cli.Session;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SystemPromptBuilderTests : IDisposable
{
    private readonly string _tempRoot;

    public SystemPromptBuilderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "w8-prompt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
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

    private static SessionLaunchContext Launch(string? appendFile = null) =>
        new([], [], null, appendFile, null);

    private static ShellPlan Shell(string kind) => new(kind, kind, [], 120000);

    [Fact]
    public void Build_OrdersAllSectionsAndIncludesRuntimeNotes()
    {
        var cwd = Path.Combine(_tempRoot, "project");
        Directory.CreateDirectory(cwd);
        var appendFile = Path.Combine(_tempRoot, "append.md");
        File.WriteAllText(appendFile, "Appended rules body");

        var config = new WaitConfig
        {
            DefaultAgent = "build",
            Agents = new Dictionary<string, AgentConfig>
            {
                ["build"] = new() { System = "Agent rules body" },
            },
        };
        var skills = new List<SkillInfo>
        {
            new("alpha", "Alpha skill", Path.Combine(_tempRoot, "alpha"), Path.Combine(_tempRoot, "alpha", "SKILL.md")),
        };
        var commands = new List<CommandInfo>
        {
            new("review", "Review code", "review.md"),
        };

        var prompt = SystemPromptBuilder.Build(
            config,
            Launch(appendFile),
            cwd,
            Shell("git-bash"),
            skills,
            new List<string> { "magpie", "github" },
            commands);

        Assert.Contains("WAIT (w8)", prompt);
        Assert.Contains(cwd, prompt);
        Assert.Contains("git-bash", prompt);
        Assert.Contains("POSIX shell syntax", prompt);
        Assert.Contains("local://<N>.log", prompt);
        Assert.Contains("path: \"local://<N>.log\"", prompt);
        Assert.Contains("one-shot", prompt);
        Assert.Contains("2000 lines", prompt);
        Assert.Contains("offset/limit", prompt);
        Assert.Contains("edit", prompt);
        Assert.Contains("write", prompt);

        Assert.Contains("# Agent instructions\n\nAgent rules body", prompt);
        Assert.Contains("# Appended system prompt\n\nAppended rules body", prompt);
        Assert.Contains("SKILL.md", prompt);
        Assert.Contains("- alpha: Alpha skill（skill: alpha）", prompt);
        Assert.Contains("# MCP servers", prompt);
        Assert.Contains("- magpie", prompt);
        Assert.Contains("- github", prompt);
        Assert.Contains("- /review: Review code", prompt);

        var baseIndex = prompt.IndexOf("You are WAIT", StringComparison.Ordinal);
        var agentIndex = prompt.IndexOf("# Agent instructions", StringComparison.Ordinal);
        var appendIndex = prompt.IndexOf("# Appended system prompt", StringComparison.Ordinal);
        var skillsIndex = prompt.IndexOf("# Skills", StringComparison.Ordinal);
        var mcpIndex = prompt.IndexOf("# MCP servers", StringComparison.Ordinal);
        var commandsIndex = prompt.IndexOf("# Commands", StringComparison.Ordinal);

        Assert.True(baseIndex >= 0);
        Assert.True(baseIndex < agentIndex);
        Assert.True(agentIndex < appendIndex);
        Assert.True(appendIndex < skillsIndex);
        Assert.True(skillsIndex < mcpIndex);
        Assert.True(mcpIndex < commandsIndex);

        Assert.Equal(prompt.Trim(), prompt);
        Assert.DoesNotContain("\n\n\n", prompt);
        Assert.Equal(prompt, SystemPromptBuilder.Build(config, Launch(appendFile), cwd, Shell("git-bash"), skills, new List<string> { "magpie", "github" }, commands));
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
            Launch(),
            _tempRoot,
            Shell(kind),
            [],
            []);

        Assert.Contains(kind, prompt);
        Assert.Contains(expectedSyntax, prompt);
        Assert.Contains("do not assume any other shell is available", prompt);
    }

    [Fact]
    public void Build_ReadsCwdAgentsAndReadsAllFilesAtNearestAncestorWhenCwdHasNone()
    {
        var parent = Path.Combine(_tempRoot, "repo");
        var cwd = Path.Combine(parent, "src");
        Directory.CreateDirectory(cwd);
        File.WriteAllText(Path.Combine(parent, "AGENTS.md"), "Parent agents text");
        File.WriteAllText(Path.Combine(parent, "WAIT.md"), "Parent wait text");
        File.WriteAllText(Path.Combine(cwd, "AGENTS.md"), "Cwd agents text");

        var withCwd = SystemPromptBuilder.Build(new WaitConfig(), Launch(), cwd, Shell("pwsh"), [], []);

        Assert.Contains("# AGENTS.md (AGENTS.md)", withCwd);
        Assert.Contains("Cwd agents text", withCwd);
        Assert.DoesNotContain("Parent agents text", withCwd);
        Assert.DoesNotContain("Parent wait text", withCwd);

        File.Delete(Path.Combine(cwd, "AGENTS.md"));
        var fromParent = SystemPromptBuilder.Build(new WaitConfig(), Launch(), cwd, Shell("pwsh"), [], []);

        Assert.Contains("# AGENTS.md (../AGENTS.md)", fromParent);
        Assert.Contains("Parent agents text", fromParent);
        Assert.Contains("# WAIT.md (../WAIT.md)", fromParent);
        Assert.Contains("Parent wait text", fromParent);
        Assert.True(
            fromParent.IndexOf("Parent agents text", StringComparison.Ordinal) <
            fromParent.IndexOf("Parent wait text", StringComparison.Ordinal));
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

        var prompt = SystemPromptBuilder.Build(config, Launch(), cwd, Shell("cmd"), [], []);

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
        Assert.Contains("# guide.md (docs/guide.md)", prompt);
        Assert.Contains("# deep.md (docs/nested/deep.md)", prompt);
        Assert.Contains("# notes.txt (docs/notes.txt)", prompt);
    }

    [Fact]
    public void Build_AgentSectionHonorsDefaultAgent()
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

        var planned = SystemPromptBuilder.Build(config, Launch(), _tempRoot, Shell("pwsh"), [], []);
        Assert.Contains("# Agent instructions\n\nPlan system", planned);
        Assert.DoesNotContain("Build system", planned);

        config.DefaultAgent = null;
        var defaulted = SystemPromptBuilder.Build(config, Launch(), _tempRoot, Shell("pwsh"), [], []);
        Assert.Contains("# Agent instructions\n\nBuild system", defaulted);
        Assert.DoesNotContain("Plan system", defaulted);

        config.DefaultAgent = "empty";
        var empty = SystemPromptBuilder.Build(config, Launch(), _tempRoot, Shell("pwsh"), [], []);
        Assert.DoesNotContain("# Agent instructions", empty);
    }

    [Fact]
    public void Build_AppendSystemPromptMissingOrEmptyIsIgnored()
    {
        var missing = Path.Combine(_tempRoot, "does-not-exist.md");
        var prompt = SystemPromptBuilder.Build(new WaitConfig(), Launch(missing), _tempRoot, Shell("pwsh"), [], []);
        Assert.DoesNotContain("# Appended system prompt", prompt);

        var emptyFile = Path.Combine(_tempRoot, "empty.md");
        File.WriteAllText(emptyFile, "   \n");
        var emptyPrompt = SystemPromptBuilder.Build(new WaitConfig(), Launch(emptyFile), _tempRoot, Shell("pwsh"), [], []);
        Assert.DoesNotContain("# Appended system prompt", emptyPrompt);

        var realFile = Path.Combine(_tempRoot, "append.txt");
        File.WriteAllText(realFile, "Extra append instructions");
        var appended = SystemPromptBuilder.Build(new WaitConfig(), Launch(realFile), _tempRoot, Shell("pwsh"), [], []);
        Assert.Contains("# Appended system prompt\n\nExtra append instructions", appended);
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

        var prompt = SystemPromptBuilder.Build(new WaitConfig(), Launch(), _tempRoot, Shell("pwsh"), skills, []);

        Assert.Contains("- huge: Huge skill summary（skill: huge）", prompt);
        Assert.DoesNotContain(bodyMarker, prompt);
        Assert.Contains("# Skills", prompt);
        Assert.DoesNotContain("# MCP servers", prompt);
        Assert.DoesNotContain("# Commands", prompt);

        var minimal = SystemPromptBuilder.Build(new WaitConfig(), Launch(), _tempRoot, Shell("pwsh"), [], [], []);
        Assert.DoesNotContain("# Skills", minimal);
        Assert.DoesNotContain("# MCP servers", minimal);
        Assert.DoesNotContain("# Commands", minimal);
        Assert.DoesNotContain("\n\n\n", minimal);
        Assert.Equal(minimal.Trim(), minimal);
    }
}
