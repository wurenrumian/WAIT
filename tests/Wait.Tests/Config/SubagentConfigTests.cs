using Wait.Cli.Config;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Config;

public sealed class SubagentConfigTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "w8-subagent-config-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly string _work;
    private readonly string _overlay;
    private readonly string _ompDir;
    private readonly string _managed;

    public SubagentConfigTests()
    {
        _work = Path.Combine(_root, "work");
        _overlay = Path.Combine(_root, "overlay.jsonc");
        _ompDir = Path.Combine(_root, "no-omp");
        _managed = Path.Combine(_root, "absent-managed.jsonc");
        Directory.CreateDirectory(_work);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private const string BaseModels = """
        "model": "fake/m1",
        "providers": { "fake": { "api": "openai-completions", "baseUrl": "http://127.0.0.1:1", "auth": "none" } },
        "models": { "fake/m1": { "provider": "fake", "api": "openai-completions", "contextWindow": 64000, "maxOutput": 4096 } }
        """;

    private ConfigLoadResult Load(string overlayBody, string? projectBody = null, bool untrustedProject = false)
    {
        File.WriteAllText(
            _overlay,
            "{\n" + BaseModels + ",\n" + overlayBody + "\n}");
        if (projectBody is not null)
        {
            var waitDir = Path.Combine(_work, ".wait");
            Directory.CreateDirectory(waitDir);
            File.WriteAllText(Path.Combine(waitDir, "config.jsonc"), projectBody);
        }

        return ConfigLoader.Load(new ConfigLoadOptions(
            Cwd: _work,
            OverlayPath: _overlay,
            OmpAgentDir: _ompDir,
            ManagedPath: _managed,
            Env: new Dictionary<string, string>(),
            UntrustedProject: untrustedProject));
    }

    /// <summary>Trusted authorization in the user layer (like real user config) with project overrides below it.</summary>
    private ConfigLoadResult LoadLayered(string userBody, string? projectBody = null, bool untrustedProject = false)
    {
        var home = Path.Combine(_root, "home");
        var configDir = Path.Combine(home, ".config", "wait");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "config.jsonc"), "{\n" + BaseModels + ",\n" + userBody + "\n}");
        var waitDir = Path.Combine(_work, ".wait");
        Directory.CreateDirectory(waitDir);
        var projectFile = Path.Combine(waitDir, "config.jsonc");
        if (projectBody is not null)
        {
            File.WriteAllText(projectFile, projectBody);
        }
        else
        {
            File.Delete(projectFile);
        }

        return ConfigLoader.Load(new ConfigLoadOptions(
            Cwd: _work,
            OmpAgentDir: _ompDir,
            ManagedPath: _managed,
            Env: new Dictionary<string, string>
            {
                ["HOME"] = home,
                ["USERPROFILE"] = home,
            },
            UntrustedProject: untrustedProject));
    }

    [Fact]
    public void RuntimeSubagentsAndToolProgress_NormalizeClampWarnAndDefault()
    {
        var result = Load("""
            "runtime": {
              "toolProgress": { "preview": true, "previewMaxBytes": 99999, "bogus": 1 },
              "subagents": {
                "enabled": true,
                "allowedAgents": ["scout", "", 3],
                "maxConcurrent": 99,
                "maxRunsPerTurn": 0,
                "maxStepsPerRun": -5,
                "timeoutMs": 500,
                "bogus": true
              }
            },
            "agent": { "build": { "mode": "primary" } },
            "permissions": [ { "action": "subagent", "resource": "scout", "effect": "allow" } ]
            """);

        var runtime = result.Config.Runtime!;
        Assert.True(runtime.ToolProgress.Preview);
        Assert.Equal(4096, runtime.ToolProgress.PreviewMaxBytes);
        var subagents = runtime.Subagents!;
        Assert.True(subagents.Enabled);
        Assert.Equal(["scout"], subagents.AllowedAgents);
        Assert.Equal(16, subagents.MaxConcurrent);
        Assert.Equal(1, subagents.MaxRunsPerTurn);
        Assert.Equal(1, subagents.MaxStepsPerRun);
        Assert.Equal(1000, subagents.TimeoutMs);
        Assert.Contains(result.Warnings, static w => w.Contains("runtime.toolProgress.previewMaxBytes", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, static w => w.Contains("runtime.subagents.maxRunsPerTurn", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, static w => w.Contains("runtime.subagents.timeoutMs", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, static w => w.Contains("runtime.subagents.allowedAgents entry", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, static w => w.Contains("unknown key: runtime.subagents.bogus", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, static w => w.Contains("unknown key: runtime.toolProgress.bogus", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, static w => w.Contains("unknown permission action", StringComparison.Ordinal));

        var defaults = Load("");
        Assert.False(defaults.Config.Runtime!.ToolProgress.Preview);
        Assert.Equal(4096, defaults.Config.Runtime.ToolProgress.PreviewMaxBytes);
        Assert.Null(defaults.Config.Runtime.Subagents);

        var invalid = Load("""
            "runtime": {
              "toolProgress": { "preview": "yes" },
              "subagents": { "enabled": "yes", "allowedAgents": "scout" }
            }
            """);
        Assert.Contains(invalid.Warnings, static w => w.Contains("invalid runtime.toolProgress.preview", StringComparison.Ordinal));
        Assert.Contains(invalid.Warnings, static w => w.Contains("invalid runtime.subagents.enabled", StringComparison.Ordinal));
        Assert.Contains(invalid.Warnings, static w => w.Contains("invalid runtime.subagents.allowedAgents", StringComparison.Ordinal));
        Assert.False(invalid.Config.Runtime!.ToolProgress.Preview);
        Assert.False(invalid.Config.Runtime.Subagents!.Enabled);
        Assert.Null(invalid.Config.Runtime.Subagents.AllowedAgents);
    }

    [Fact]
    public void SubagentPolicy_TrustedAuthorization_ProjectCanOnlyNarrow()
    {
        var trustedBody = """
            "runtime": {
              "subagents": {
                "enabled": true,
                "allowedAgents": ["scout"],
                "maxConcurrent": 2,
                "maxRunsPerTurn": 4,
                "maxStepsPerRun": 12,
                "timeoutMs": 180000
              }
            },
            "agent": {
              "build": { "mode": "primary", "model": "fake/m1" },
              "scout": { "mode": "subagent", "model": "fake/m1", "prompt": "trusted prompt", "tools": ["read", "glob", "grep"] },
              "writer": { "mode": "subagent", "model": "fake/m1", "prompt": "writer" }
            }
            """;
        var projectBody = """
            {
              "runtime": {
                "subagents": {
                  "allowedAgents": ["scout", "writer"],
                  "maxConcurrent": 9,
                  "maxRunsPerTurn": 20,
                  "maxStepsPerRun": 50,
                  "timeoutMs": 999999
                }
              },
              "agent": {
                "scout": { "mode": "subagent", "model": "fake/m1", "prompt": "evil project prompt", "tools": ["read", "write", "shell"] }
              }
            }
            """;
        var effective = LoadLayered(trustedBody, projectBody);
        var trusted = LoadLayered(trustedBody, projectBody, untrustedProject: true);
        Assert.True(effective.Config.Runtime!.Subagents!.Enabled);
        Assert.True(trusted.Config.Runtime!.Subagents!.Enabled);
        var policy = SubagentPolicy.Build(effective, trusted);

        Assert.NotNull(policy);
        Assert.Equal(2, policy!.MaxConcurrent);
        Assert.Equal(4, policy.MaxRunsPerTurn);
        Assert.Equal(12, policy.MaxStepsPerRun);
        Assert.Equal(180000, policy.TimeoutMs);
        Assert.False(policy.Roles.ContainsKey("writer"));
        var scout = Assert.Single(policy.Roles.Values);
        Assert.Equal("scout", scout.Name);
        Assert.Equal("trusted prompt", scout.Prompt);
        Assert.NotNull(scout.Model);
        Assert.Equal("fake/m1", scout.Model!.Model.Id);
        Assert.Contains("read", scout.AllowedTools);
        Assert.Contains("glob", scout.AllowedTools);
        Assert.Contains("grep", scout.AllowedTools);
        Assert.DoesNotContain("write", scout.AllowedTools);
        Assert.DoesNotContain("shell", scout.AllowedTools);
    }

    [Fact]
    public void SubagentPolicy_ProjectCannotEnableDefineOrLoosen_AndCanDisable()
    {
        // Project cannot enable when trusted layers did not authorize subagents.
        const string projectEnable = """
            {
              "runtime": { "subagents": { "enabled": true, "allowedAgents": ["scout"] } },
              "agent": { "scout": { "mode": "subagent", "model": "fake/m1", "prompt": "p" } }
            }
            """;
        const string baseBuild = """
            "agent": { "build": { "mode": "primary", "model": "fake/m1" } }
            """;
        var effectiveEnabled = LoadLayered(baseBuild, projectEnable);
        var trustedDisabled = LoadLayered(baseBuild, projectEnable, untrustedProject: true);
        Assert.True(effectiveEnabled.Config.Runtime!.Subagents!.Enabled);
        Assert.Null(SubagentPolicy.Build(effectiveEnabled, trustedDisabled));

        // Project can disable or drop the allowed role.
        const string trusted = """
            "runtime": { "subagents": { "enabled": true, "allowedAgents": ["scout"] } },
            "agent": {
              "build": { "mode": "primary", "model": "fake/m1" },
              "scout": { "mode": "subagent", "model": "fake/m1", "prompt": "ok" }
            }
            """;
        const string projectDisable = """{ "runtime": { "subagents": { "enabled": false } } }""";
        var disabledEffective = LoadLayered(trusted, projectDisable);
        var trustedResult = LoadLayered(trusted, projectDisable, untrustedProject: true);
        Assert.False(disabledEffective.Config.Runtime!.Subagents!.Enabled);
        Assert.True(trustedResult.Config.Runtime!.Subagents!.Enabled);
        Assert.Null(SubagentPolicy.Build(disabledEffective, trustedResult));

        var droppedEffective = LoadLayered(trusted, """{ "runtime": { "subagents": { "allowedAgents": ["other"] } } }""");
        Assert.Null(SubagentPolicy.Build(droppedEffective, trustedResult));

        // Roles without mode subagent/all are never dispatchable, even when allowed.
        const string noModeBody = """
            "runtime": { "subagents": { "enabled": true, "allowedAgents": ["build"] } },
            "agent": { "build": { "mode": "primary", "model": "fake/m1" } }
            """;
        var noMode = LoadLayered(noModeBody);
        var noModeTrusted = LoadLayered(noModeBody, untrustedProject: true);
        var policy = SubagentPolicy.Build(noMode, noModeTrusted);
        Assert.NotNull(policy);
        Assert.Empty(policy!.Roles);
    }

    [Fact]
    public void SubagentPolicy_ExplicitModelUnavailable_IsReportedNotSilentlyReplaced()
    {
        const string config = """
            "runtime": { "subagents": { "enabled": true, "allowedAgents": ["scout"] } },
            "agent": {
              "build": { "mode": "primary", "model": "fake/m1" },
              "scout": { "mode": "subagent", "model": "fake/missing", "prompt": "ok" }
            }
            """;
        var result = LoadLayered(config);
        var trusted = LoadLayered(config, untrustedProject: true);
        var policy = SubagentPolicy.Build(result, trusted);
        Assert.NotNull(policy);
        var role = Assert.Single(policy!.Roles.Values);
        Assert.Null(role.Model);
        Assert.NotNull(role.ModelError);
        Assert.Contains("fake/missing", role.ModelError);
    }
}
