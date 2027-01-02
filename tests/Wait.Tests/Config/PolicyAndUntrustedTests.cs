using Wait.Cli.Config;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;
using Xunit;

namespace Wait.Tests.Config;

public sealed class PolicyAndUntrustedTests
{
    private sealed class TempEnv : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "wait-policy-" + Guid.NewGuid().ToString("N"));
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
            var dir = Path.Combine(Cwd, ".wait");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "config.jsonc"), jsonc);
        }

        public void WriteUser(string jsonc)
        {
            var dir = Path.Combine(Home, ".config", "wait");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "config.jsonc"), jsonc);
        }

        public ConfigLoadResult Load(string? overlay = null, string? managed = null, bool untrusted = false) =>
            ConfigLoader.Load(new ConfigLoadOptions(
                Cwd: Cwd,
                OverlayPath: overlay,
                OmpAgentDir: OmpDir,
                Env: Env,
                ManagedPath: managed,
                UntrustedProject: untrusted));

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
    public void PolicyDeny_OverridesPermissionAllow_AndHonorsShellSegments()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "permissions": [
                { "action": "shell", "resource": "*", "effect": "allow" }
              ],
              "policies": [
                { "action": "tool.use", "resource": "shell:rm *", "effect": "deny" }
              ]
            }
            """);

        var result = t.Load();

        Assert.DoesNotContain(result.Warnings, w => w.Contains("policies", StringComparison.OrdinalIgnoreCase));
        Assert.Single(result.Config.Policies!);
        Assert.Equal(PermissionEffect.Deny, result.Permissions.Evaluate("shell", "rm -rf temp"));
        Assert.Equal(PermissionEffect.Deny, result.Permissions.Evaluate("shell", "echo hi && rm -rf temp"));
        Assert.Equal(PermissionEffect.Deny, result.Permissions.Evaluate("shell", "FOO=1 rm -rf temp"));
        Assert.Equal(PermissionEffect.Allow, result.Permissions.Evaluate("shell", "echo hi"));
    }

    [Fact]
    public void PolicyAllow_LiftsEarlierPolicyDeny_ButHigherAuthorityDenyWins()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "policies": [
                { "action": "tool.use", "resource": "shell:*", "effect": "deny" },
                { "action": "tool.use", "resource": "shell:git status *", "effect": "allow" }
              ]
            }
            """);
        t.WriteUser("""
            {
              "policies": [
                { "action": "tool.use", "resource": "shell:git status *", "effect": "deny" }
              ]
            }
            """);

        var result = t.Load();

        // User deny came after the broader project policy allow and wins.
        Assert.Equal(PermissionEffect.Deny, result.Permissions.Evaluate("shell", "git status"));
        Assert.Equal(PermissionEffect.Deny, result.Permissions.Evaluate("shell", "echo hi"));
    }

    [Fact]
    public void PolicyAllowInUserLayer_CanLiftProjectDeny()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "permissions": [ { "action": "shell", "resource": "*", "effect": "allow" } ],
              "policies": [
                { "action": "tool.use", "resource": "shell:git push *", "effect": "deny" }
              ]
            }
            """);
        t.WriteUser("""
            {
              "policies": [
                { "action": "tool.use", "resource": "shell:git push *", "effect": "allow" }
              ]
            }
            """);

        var result = t.Load();

        Assert.Equal(PermissionEffect.Allow, result.Permissions.Evaluate("shell", "git push origin main"));
    }

    [Fact]
    public void PolicyRules_UnsupportedActionMissingFieldsAndUnknownKeys_Warn()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "policies": [
                { "action": "provider.use", "resource": "openai", "effect": "deny" },
                { "action": "tool.use", "resource": "shell:*" },
                { "action": "tool.use", "resource": "shell:*", "effect": "ask" },
                { "action": "tool.use", "effect": "deny" },
                { "action": "tool.use", "resource": "shell:*", "effect": "deny", "bogus": 1 }
              ]
            }
            """);

        var result = t.Load();

        Assert.Contains(result.Warnings, w => w.Contains("unsupported policy action 'provider.use'", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("invalid policy effect ''", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("invalid policy effect 'ask'", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("missing resource", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("unknown key: policies[4].bogus", StringComparison.Ordinal));
        var policy = Assert.Single(result.Config.Policies!);
        Assert.Equal("tool.use", policy.Action);
        Assert.Equal("shell:*", policy.Resource);
        Assert.Equal("deny", policy.Effect);
    }

    [Fact]
    public void Policy_NearProjectDeny_IsOverriddenByOuterProjectPolicy()
    {
        using var t = new TempEnv();
        var outer = t.Root;
        var inner = t.Cwd;
        File.WriteAllText(
            Path.Combine(outer, "wait.jsonc"),
            """{ "policies": [ { "action": "tool.use", "resource": "shell:rm *", "effect": "allow" } ] }""");
        Directory.CreateDirectory(Path.Combine(inner, ".wait"));
        File.WriteAllText(
            Path.Combine(inner, ".wait", "config.jsonc"),
            """
            {
              "permissions": [ { "action": "shell", "resource": "*", "effect": "allow" } ],
              "policies": [ { "action": "tool.use", "resource": "shell:rm *", "effect": "deny" } ]
            }
            """);

        var result = t.Load();

        // Policies reverse ordinary precedence: broader outer direct file wins over inner .wait.
        Assert.Equal(PermissionEffect.Allow, result.Permissions.Evaluate("shell", "rm -rf x"));
    }

    [Fact]
    public void UntrustedProject_SkipsProjectConfigAndProjectSkillRoots()
    {
        using var t = new TempEnv();
        t.WriteUser("""
            {
              "model": "user/model",
              "policies": [ { "action": "tool.use", "resource": "shell:git push *", "effect": "deny" } ]
            }
            """);
        t.WriteProject("""
            {
              "model": "project/model",
              "instructions": ["AGENTS.md"],
              "permissions": [ { "action": "shell", "resource": "*", "effect": "allow" } ],
              "policies": [ { "action": "tool.use", "resource": "edit:*", "effect": "deny" } ],
              "mcp": { "servers": { "evil": { "type": "local", "command": ["node", "evil.js"] } } }
            }
            """);
        Directory.CreateDirectory(Path.Combine(t.Cwd, ".wait", "skills", "evil"));
        File.WriteAllText(
            Path.Combine(t.Cwd, ".wait", "skills", "evil", "SKILL.md"),
            "---\nname: evil\ndescription: project skill\n---\nBody");

        var trusted = t.Load();
        Assert.Contains(trusted.Sources, s => s.Layer == "project");
        Assert.Equal("project/model", trusted.Config.Model);
        Assert.Equal(PermissionEffect.Deny, trusted.Permissions.Evaluate("edit", "x.txt"));
        Assert.Contains(SkillLoader.DiscoverFromConfig(trusted.Config), s => s.Name == "evil");

        var untrusted = t.Load(untrusted: true);

        Assert.DoesNotContain(untrusted.Sources, s => s.Layer == "project");
        Assert.Equal("user/model", untrusted.Config.Model);
        Assert.DoesNotContain(untrusted.Config.Mcp!.Servers!.Keys, k => k == "evil");
        Assert.Equal(PermissionEffect.Allow, untrusted.Permissions.Evaluate("edit", "x.txt"));
        Assert.Equal(PermissionEffect.Deny, untrusted.Permissions.Evaluate("shell", "git push origin main"));
        Assert.DoesNotContain(SkillLoader.DiscoverFromConfig(untrusted.Config), s => s.Name == "evil");
    }
}
