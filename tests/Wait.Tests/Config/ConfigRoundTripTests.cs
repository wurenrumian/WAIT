using System.Text.Json;
using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Config;

public sealed class ConfigRoundTripTests
{
    [Fact]
    public void DumpedConfig_WithSkillsOptions_ReloadsWithoutUnknownTopLevelKeyWarning()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-config-roundtrip-" + Guid.NewGuid().ToString("N")[..12]);
        var home = Path.Combine(root, "home");
        var cwd = Path.Combine(root, "proj");
        var omp = Path.Combine(root, "omp");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(Path.Combine(cwd, ".wait"));
        Directory.CreateDirectory(omp);
        try
        {
            File.WriteAllText(
                Path.Combine(cwd, ".wait", "config.jsonc"),
                """
                {
                  "skills": { "paths": ["skills"], "disable": true },
                  "sessions": { "retentionDays": 14, "pruneOnStart": true }
                }
                """);

            var env = new Dictionary<string, string>
            {
                ["HOME"] = home,
                ["USERPROFILE"] = home,
                ["PI_CODING_AGENT_DIR"] = omp,
            };
            var first = ConfigLoader.Load(new ConfigLoadOptions(Cwd: cwd, OmpAgentDir: omp, Env: env));
            Assert.True(first.Config.SkillsOptions!.Disable);
            Assert.Equal(14, first.Config.Sessions!.RetentionDays);

            var dumped = JsonSerializer.Serialize(first.Config, WaitJsonContext.Compact.WaitConfig);
            var overlay = Path.Combine(root, "overlay.jsonc");
            File.WriteAllText(overlay, dumped);

            var reloaded = ConfigLoader.Load(new ConfigLoadOptions(Cwd: cwd, OverlayPath: overlay, OmpAgentDir: omp, Env: env));

            Assert.DoesNotContain(reloaded.Warnings, w => w.Contains("unknown top-level key: skillsOptions", StringComparison.Ordinal));
            Assert.True(reloaded.Config.SkillsOptions!.Disable);
            Assert.Equal(["skills"], reloaded.Config.SkillsOptions.Paths);
            Assert.Equal(14, reloaded.Config.Sessions!.RetentionDays);
            Assert.True(reloaded.Config.Sessions.PruneOnStart);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void AgentPermissions_StillMergeLowToHighAcrossLayers()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-config-perm-merge-" + Guid.NewGuid().ToString("N")[..12]);
        var home = Path.Combine(root, "home");
        var cwd = Path.Combine(root, "proj");
        var omp = Path.Combine(root, "omp");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(Path.Combine(cwd, ".wait"));
        Directory.CreateDirectory(omp);
        try
        {
            File.WriteAllText(
                Path.Combine(cwd, ".wait", "config.jsonc"),
                """
                {
                  "agents": {
                    "build": {
                      "permissions": [ { "action": "shell", "resource": "low *", "effect": "deny" } ]
                    }
                  }
                }
                """);
            var overlay = Path.Combine(root, "overlay.jsonc");
            File.WriteAllText(
                overlay,
                """
                {
                  "agents": {
                    "build": {
                      "permissions": [ { "action": "shell", "resource": "high *", "effect": "allow" } ]
                    }
                  }
                }
                """);

            var env = new Dictionary<string, string>
            {
                ["HOME"] = home,
                ["USERPROFILE"] = home,
                ["PI_CODING_AGENT_DIR"] = omp,
            };
            var result = ConfigLoader.Load(new ConfigLoadOptions(Cwd: cwd, OverlayPath: overlay, OmpAgentDir: omp, Env: env));

            var rules = result.Config.Agents!["build"].Permissions!
                .Select(r => $"{r.Action}:{r.Resource}:{r.Effect}")
                .ToArray();
            Assert.Equal(["shell:low *:deny", "shell:high *:allow"], rules);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

}
