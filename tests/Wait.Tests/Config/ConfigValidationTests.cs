using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Config;

/// <summary>Config diagnostics: unknown nested keys, clamping, permission and model-resolution warnings.</summary>
public sealed class ConfigValidationTests
{
    private sealed class TempEnv : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "wait-validation-" + Guid.NewGuid().ToString("N"));
        public string Home => Path.Combine(Root, "home");
        public string Cwd => Path.Combine(Root, "proj");
        public string OmpDir => Path.Combine(Root, "omp");
        public Dictionary<string, string> Env { get; }

        public TempEnv()
        {
            Directory.CreateDirectory(Home);
            Directory.CreateDirectory(Cwd);
            Directory.CreateDirectory(OmpDir);
            Env = new Dictionary<string, string>
            {
                ["HOME"] = Home,
                ["USERPROFILE"] = Home,
                ["PI_CODING_AGENT_DIR"] = OmpDir,
            };
        }

        public void WriteProject(string jsonc)
        {
            Directory.CreateDirectory(Path.Combine(Cwd, ".wait"));
            File.WriteAllText(Path.Combine(Cwd, ".wait", "config.jsonc"), jsonc);
        }

        public ConfigLoadResult Load() => ConfigLoader.Load(new ConfigLoadOptions(
            Cwd: Cwd,
            OmpAgentDir: OmpDir,
            Env: Env));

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

    [Fact]
    public void NestedUnknownKeys_WarnWithDottedPath()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "compaction": { "autoCompact": true },
              "runtime": { "maxToolStep": 5 },
              "retry": { "attempt": 2 },
              "agent": { "build": { "temprature": 0.2 } },
              "models": {
                "p/m": {
                  "contextWindows": 1000,
                  "compatibility": { "supportsStores": true }
                }
              },
              "mcp": { "servers": { "gh": { "env": { "A": "1" } } } }
            }
            """);

        var result = t.Load();

        Assert.Contains(result.Warnings, w => w.StartsWith("unknown key: compaction.autoCompact ", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("unknown key: runtime.maxToolStep ", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("unknown key: retry.attempt ", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("unknown key: agent.build.temprature ", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("unknown key: models.p/m.contextWindows ", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("unknown key: models.p/m.compatibility.supportsStores ", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("unknown key: mcp.servers.gh.env ", StringComparison.Ordinal));
    }

    [Fact]
    public void OutOfRangeValues_AreClampedWithWarning()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "retry": { "attempts": 99, "maxDelayMs": -5 },
              "runtime": { "shutdownTimeoutMs": 50 }
            }
            """);

        var result = t.Load();

        Assert.Contains(result.Warnings, w => w.Contains("retry.attempts 99 out of range (1..10)", StringComparison.Ordinal) && w.Contains("clamped to 10", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("retry.maxDelayMs -5 out of range (0..600000)", StringComparison.Ordinal) && w.Contains("clamped to 0", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("runtime.shutdownTimeoutMs 50 out of range (100..60000)", StringComparison.Ordinal) && w.Contains("clamped to 100", StringComparison.Ordinal));
        Assert.Equal(10, result.Config.Retry!.Attempts);
        Assert.Equal(0, result.Config.Retry.MaxDelayMs);
        Assert.Equal(100, result.Config.Runtime!.ShutdownTimeoutMs);
    }

    [Fact]
    public void PermissionRules_InvalidEffectAndUnknownAction_Warn()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "permissions": [
                { "action": "edit", "resource": "*", "effect": "denny" },
                { "action": "shel", "resource": "rm -rf *", "effect": "deny" },
                { "action": "github_*", "resource": "*", "effect": "allow" }
              ],
              "agent": {
                "build": {
                  "permission": [
                    { "action": "shell", "resource": "echo *", "effect": "deny" },
                    { "action": "fetch", "resource": "*", "effect": "allow" }
                  ]
                }
              }
            }
            """);

        var result = t.Load();

        Assert.Contains(result.Warnings, w => w.Contains("invalid permission effect 'denny'", StringComparison.Ordinal) && w.Contains("(permissions[0])", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("unknown permission action 'shel'", StringComparison.Ordinal) && w.Contains("(permissions[1])", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("unknown permission action 'fetch'", StringComparison.Ordinal) && w.Contains("agent.build.permission[1]", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("github_*", StringComparison.Ordinal));

        // Effect typo still degrades to ask instead of allow.
        Assert.Equal("ask", result.Permissions.Evaluate("edit", "any.txt").ToString().ToLowerInvariant());
        Assert.Contains(result.Config.Permissions!, r => r.Action == "edit" && r.Resource == "*" && r.Effect == "denny");
    }

    [Fact]
    public void UnresolvedModelAndDefaultAgent_Warn_ButAbsentModelStaysQuiet()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "model": "p/missing",
              "default_agent": "ghost",
              "providers": { "p": {} },
              "models": { "p/real": {} }
            }
            """);

        var result = t.Load();

        Assert.Contains(result.Warnings, w => w.Contains("model 'p/missing' does not match any configured model", StringComparison.Ordinal) && w.Contains("p/real", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("default_agent 'ghost' is not an available agent", StringComparison.Ordinal));
        Assert.Null(result.Catalog.DefaultModelId);

        using var quiet = new TempEnv();
        quiet.WriteProject("""{ "compaction": { "auto": true } }""");
        Assert.Empty(quiet.Load().Warnings);
    }
}
