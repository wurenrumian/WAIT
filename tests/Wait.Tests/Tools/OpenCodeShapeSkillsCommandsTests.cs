using Wait.Cli.Config;
using Wait.Cli.Session;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class OpenCodeShapeSkillsCommandsTests : IDisposable
{
    private readonly string _tempRoot;

    public OpenCodeShapeSkillsCommandsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "w8-oc-tools-" + Guid.NewGuid().ToString("N"));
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
            // Best-effort cleanup.
        }
    }

    private sealed class Env : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "w8-oc-tools-env-" + Guid.NewGuid().ToString("N"));
        public string Home => Path.Combine(Root, "home");
        public string Cwd => Path.Combine(Root, "proj");
        public string OmpDir => Path.Combine(Root, "omp");
        public Dictionary<string, string> Variables { get; }

        public Env()
        {
            Directory.CreateDirectory(Home);
            Directory.CreateDirectory(Cwd);
            Directory.CreateDirectory(OmpDir);
            Variables = new Dictionary<string, string>
            {
                ["HOME"] = Home,
                ["USERPROFILE"] = Home,
                ["PI_CODING_AGENT_DIR"] = OmpDir,
            };
        }

        public void WriteConfig(string json)
        {
            var dir = Path.Combine(Cwd, ".wait");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "config.jsonc"), json);
        }

        public ConfigLoadResult Load()
        {
            return ConfigLoader.Load(new ConfigLoadOptions(Cwd: Cwd, OmpAgentDir: OmpDir, Env: Variables));
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static string WriteSkill(string root, string dirName, string skillName)
    {
        var dir = Path.Combine(root, dirName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, "SKILL.md"),
            $"---\nname: {skillName}\ndescription: {skillName} description\n---\nbody\n");
        return dir;
    }

    [Fact]
    public void CommandMap_OverridesDirectoryCommand_AndPreservesFields()
    {
        using var e = new Env();
        var commandsDir = Path.Combine(e.Root, "commands");
        Directory.CreateDirectory(commandsDir);
        File.WriteAllText(
            Path.Combine(commandsDir, "review.md"),
            "---\ndescription: Dir review\n---\nDir template\n");
        File.WriteAllText(Path.Combine(commandsDir, "legacy-only.md"), "Legacy only body");

        e.WriteConfig($$"""
            {
              "commands": ["{{commandsDir.Replace("\\", "\\\\")}}"],
              "command": {
                "review": {
                  "template": "Config review template $ARGUMENTS",
                  "description": "Config review",
                  "agent": "plan",
                  "model": "p/m",
                  "subtask": true
                },
                "fresh": {
                  "template": "Fresh template\nsecond line"
                }
              }
            }
            """);

        var result = e.Load();
        var config = result.Config;
        Assert.Equal([commandsDir], config.Commands);
        Assert.Equal("Config review template $ARGUMENTS", config.Command!["review"].Template);
        Assert.Equal("plan", config.Command["review"].Agent);
        Assert.Equal("p/m", config.Command["review"].Model);
        Assert.True(config.Command["review"].Subtask);
        Assert.Equal("Fresh template\nsecond line", config.Command["fresh"].Template);
        Assert.Contains(result.Warnings, w => w.Contains("commands (array) is deprecated", StringComparison.Ordinal));

        // Merged discovery: config template overrides the same-name directory command; config-only is appended.
        var commands = CommandLoader.Discover(config.Commands ?? [], config.Command);
        Assert.Equal(["legacy-only", "review", "fresh"], commands.Select(c => c.Name).ToArray());

        var review = commands.Single(c => c.Name == "review");
        Assert.Equal("Config review", review.Description);
        Assert.Equal("plan", review.Agent);
        Assert.Equal("p/m", review.Model);
        Assert.True(review.Subtask);
        Assert.EndsWith("review.md", review.FilePath);
        Assert.Equal("Config review template $ARGUMENTS", CommandLoader.ReadTemplate(review));

        var fresh = commands.Single(c => c.Name == "fresh");
        Assert.Equal("Fresh template", fresh.Description);
        Assert.Equal(string.Empty, fresh.FilePath);
        Assert.Null(fresh.Agent);
        Assert.Equal("Fresh template\nsecond line", CommandLoader.ReadTemplate(fresh));

        // Legacy one-arg scan keeps directory commands untouched (no config map wired).
        var directoryOnly = CommandLoader.Discover(config.Commands ?? []);
        Assert.Equal(["legacy-only", "review"], directoryOnly.Select(c => c.Name).ToArray());
        Assert.Equal("Dir review", directoryOnly.Single(c => c.Name == "review").Description);
        Assert.Equal("Dir template\n", CommandLoader.ReadTemplate(directoryOnly.Single(c => c.Name == "review")));

        // DiscoverFromConfig combines both roots and command map.
        var fromConfig = CommandLoader.DiscoverFromConfig(config);
        Assert.Equal(commands.Select(c => c.Name).ToArray(), fromConfig.Select(c => c.Name).ToArray());
        Assert.Equal("Config review template $ARGUMENTS", CommandLoader.ReadTemplate(fromConfig.Single(c => c.Name == "review")));
    }

    [Fact]
    public void Skills_OpenCodePathsDisableEnabledAndOverrides()
    {
        var skillsRoot = Path.Combine(_tempRoot, "skills");
        WriteSkill(skillsRoot, "alpha", "alpha");
        WriteSkill(skillsRoot, "beta", "beta");
        WriteSkill(skillsRoot, "gamma", "gamma");

        using (var e = new Env())
        {
            e.WriteConfig($$"""
                { "skills": { "paths": ["{{skillsRoot.Replace("\\", "\\\\")}}"] } }
                """);
            var result = e.Load();
            Assert.Equal([skillsRoot], result.Config.Skills);
            Assert.Null(result.Config.SkillsOptions?.Disable);
            Assert.Equal(["alpha", "beta", "gamma"], SkillLoader.DiscoverFromConfig(result.Config).Select(s => s.Name).ToArray());
            Assert.DoesNotContain(result.Warnings, w => w.Contains("skills", StringComparison.OrdinalIgnoreCase));
        }

        using (var e = new Env())
        {
            e.WriteConfig($$"""
                {
                  "skills": {
                    "paths": ["{{skillsRoot.Replace("\\", "\\\\")}}"],
                    "enabled": ["gamma", "alpha"]
                  }
                }
                """);
            var result = e.Load();
            Assert.Equal(["gamma", "alpha"], result.Config.SkillsOptions!.Enabled);
            Assert.Equal(["alpha", "gamma"], SkillLoader.DiscoverFromConfig(result.Config).Select(s => s.Name).ToArray());
        }

        using (var e = new Env())
        {
            e.WriteConfig($$"""
                { "skills": { "paths": ["{{skillsRoot.Replace("\\", "\\\\")}}"], "disable": true } }
                """);
            var result = e.Load();
            Assert.True(result.Config.SkillsOptions!.Disable);
            Assert.Equal([skillsRoot], result.Config.SkillsOptions.Paths);
            // Effective roots are empty so existing callers (Program -> Discover(roots)) discover nothing.
            Assert.Empty(result.Config.Skills);
            Assert.Empty(SkillLoader.Discover(result.Config.Skills ?? [], result.Config.SkillsOptions));
            Assert.Empty(SkillLoader.DiscoverFromConfig(result.Config));
        }

        using (var e = new Env())
        {
            e.WriteConfig($$"""
                {
                  "skills": {
                    "paths": ["{{skillsRoot.Replace("\\", "\\\\")}}"],
                    "beta": { "disable": true }
                  },
                  "skill": {
                    "gamma": { "disable": true }
                  }
                }
                """);
            var result = e.Load();
            Assert.True(result.Config.SkillsOptions!.Entries!["beta"].IsDisabled);
            Assert.True(result.Config.SkillsOptions.Entries["gamma"].IsDisabled);
            Assert.Equal(["alpha"], SkillLoader.DiscoverFromConfig(result.Config).Select(s => s.Name).ToArray());
        }

        using (var e = new Env())
        {
            e.WriteConfig($$"""
                { "skills": ["{{skillsRoot.Replace("\\", "\\\\")}}"] }
                """);
            var result = e.Load();
            Assert.Equal([skillsRoot], result.Config.Skills);
            Assert.Contains(result.Warnings, w => w.Contains("skills (array) is deprecated", StringComparison.Ordinal));
            Assert.Equal(["alpha", "beta", "gamma"], SkillLoader.DiscoverFromConfig(result.Config).Select(s => s.Name).ToArray());
        }

        // One-arg Discover keeps existing behavior.
        Assert.Equal(["alpha", "beta", "gamma"], SkillLoader.Discover([skillsRoot]).Select(s => s.Name).ToArray());
        Assert.Empty(SkillLoader.DiscoverFromConfig(null));
    }

    [Fact]
    public void Instructions_ConfigGlobEnvAndHome_LoadInSystemPrompt_WithWarningsForMissing()
    {
        using var e = new Env();
        Directory.CreateDirectory(Path.Combine(e.Cwd, "docs", "nested"));
        Directory.CreateDirectory(Path.Combine(e.Home, "extra"));
        File.WriteAllText(Path.Combine(e.Cwd, "AGENTS.md"), "Agents block");
        File.WriteAllText(Path.Combine(e.Cwd, "docs", "guide.md"), "Guide block");
        File.WriteAllText(Path.Combine(e.Cwd, "docs", "notes.txt"), "Notes block");
        File.WriteAllText(Path.Combine(e.Cwd, "docs", "nested", "deep.md"), "Deep block");
        File.WriteAllText(Path.Combine(e.Cwd, "docs", "ignored.png"), "Png block");
        File.WriteAllText(Path.Combine(e.Home, "extra", "global.md"), "Global block");

        e.Variables["DOCS_DIR"] = "docs";
        e.WriteConfig("""
            {
              "instructions": [
                "docs/*.md",
                "docs/**/*.md",
                "CONTRIBUTING.md",
                "{env:DOCS_DIR}/notes.txt",
                "~/extra/global.md",
                "missing/*.md"
              ]
            }
            """);

        var result = e.Load();
        var instructions = result.Config.Instructions!;
        Assert.Equal("docs/*.md", instructions[0]);
        Assert.Equal("docs/notes.txt", instructions[3]);
        Assert.Contains("extra", instructions[4]);
        Assert.EndsWith("global.md", instructions[4]);
        Assert.True(Path.IsPathRooted(instructions[4]));

        var warnings = new List<string>();
        var prompt = SystemPromptBuilder.Build(
            result.Config,
            new SessionLaunchContext([], [], null, null, null),
            e.Cwd,
            new ShellPlan("cmd", "cmd", [], 120000),
            [],
            [],
            null,
            warnings.Add);

        Assert.Contains("Agents block", prompt);
        Assert.Contains("Guide block", prompt);
        Assert.Contains("Deep block", prompt);
        Assert.Contains("Notes block", prompt);
        Assert.Contains("Global block", prompt);
        Assert.DoesNotContain("Png block", prompt);

        var agentsIndex = prompt.IndexOf("Agents block", StringComparison.Ordinal);
        var guideIndex = prompt.IndexOf("Guide block", StringComparison.Ordinal);
        var deepIndex = prompt.IndexOf("Deep block", StringComparison.Ordinal);
        var notesIndex = prompt.IndexOf("Notes block", StringComparison.Ordinal);
        var globalIndex = prompt.IndexOf("Global block", StringComparison.Ordinal);
        Assert.True(agentsIndex < guideIndex);
        Assert.True(guideIndex < deepIndex);
        Assert.True(deepIndex < notesIndex);
        Assert.True(notesIndex < globalIndex);

        // guide.md matched by both globs but appears once.
        var firstGuide = prompt.IndexOf("Guide block", StringComparison.Ordinal);
        Assert.Equal(-1, prompt.IndexOf("Guide block", firstGuide + 1, StringComparison.Ordinal));

        Assert.Contains(warnings, w => w.Contains("CONTRIBUTING.md", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("missing/*.md", StringComparison.Ordinal));
    }

    [Fact]
    public void Instructions_SingleStringTolerPath_AndMissingFileIsIgnored()
    {
        using var e = new Env();
        e.WriteConfig("""
            { "instructions": "docs/only.md" }
            """);
        var result = e.Load();
        Assert.Equal(["docs/only.md"], result.Config.Instructions);

        var warnings = new List<string>();
        var prompt = SystemPromptBuilder.Build(
            result.Config,
            new SessionLaunchContext([], [], null, null, null),
            e.Cwd,
            new ShellPlan("cmd", "cmd", [], 120000),
            [],
            [],
            null,
            warnings.Add);
        Assert.Contains(warnings, w => w.Contains("docs/only.md", StringComparison.Ordinal));
    }
}
