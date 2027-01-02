using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Protocol;
using Wait.Cli.Tools.Mcp;
using Xunit;

namespace Wait.Tests.Config;

public sealed class ConfigOpenCodeShapeTests
{
    private sealed class TempEnv : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "wait-opencode-shape-" + Guid.NewGuid().ToString("N"));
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

        public void WriteFile(string relativePath, string json)
        {
            var path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json);
        }

        public void WriteProject(string subDir, string json, bool direct = false)
        {
            var dir = subDir.Length == 0 ? Cwd : Path.Combine(Cwd, subDir);
            Directory.CreateDirectory(dir);
            if (direct)
            {
                File.WriteAllText(Path.Combine(dir, "wait.jsonc"), json);
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(dir, ".wait"));
                File.WriteAllText(Path.Combine(dir, ".wait", "config.jsonc"), json);
            }
        }

        public void WriteUser(string json)
        {
            var dir = Path.Combine(Home, ".config", "wait");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "config.jsonc"), json);
        }

        public ConfigLoadResult Load(string? cwd = null, string? overlay = null, string? managed = null)
        {
            return ConfigLoader.Load(new ConfigLoadOptions(
                Cwd: cwd ?? Cwd,
                OverlayPath: overlay,
                OmpAgentDir: OmpDir,
                Env: Env,
                ManagedPath: managed));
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

    [Fact]
    public void Mcp_DisabledWins_EnabledAliasWarns_DirectAliasAndTimeoutsResolve()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "mcp": {
                "timeout": 15000,
                "servers": {
                  "remote": { "type": "remote", "url": "http://remote/mcp", "disabled": true },
                  "legacy-off": { "type": "remote", "url": "http://legacy/mcp", "enabled": false },
                  "timed": {
                    "type": "remote",
                    "url": "http://timed/mcp",
                    "timeout": { "startup": 1000, "catalog": 2000, "execution": 3000 }
                  },
                  "plain": { "type": "remote", "url": "http://plain/mcp" }
                },
                "github": { "type": "local", "command": ["gh", "serve"], "cwd": "C:/work" }
              }
            }
            """);

        var result = t.Load();
        var mcp = result.Config.Mcp!;

        Assert.Equal(15000, mcp.Timeout.Startup);
        Assert.Equal(15000, mcp.Timeout.Execution);
        Assert.True(mcp.Servers!["remote"].Disabled);
        Assert.True(mcp.Servers["legacy-off"].IsDisabled);
        Assert.Null(mcp.Servers["legacy-off"].Enabled);
        Assert.True(mcp.Servers.ContainsKey("github"));
        Assert.Equal("C:/work", mcp.Servers["github"].Cwd);
        Assert.Contains(result.Warnings, w => w.Contains("enabled is deprecated, use disabled", StringComparison.Ordinal));

        var session = new List<SessionMcpServerConfig> { new("remote", Type: "http", Url: "http://session/mcp") };
        var specs = McpManager.ResolveServers(result.Config, null, session);
        Assert.Equal(["github", "plain", "timed"], specs.Select(s => s.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        var timed = specs.Single(s => s.Name == "timed");
        Assert.Equal(3000, timed.TimeoutMs);
        Assert.Equal(1000, timed.StartupTimeoutMs);
        Assert.Equal(1000, timed.EffectiveStartupTimeoutMs);

        var plain = specs.Single(s => s.Name == "plain");
        Assert.Equal(15000, plain.TimeoutMs);
        Assert.Equal(15000, plain.EffectiveStartupTimeoutMs);

        var github = specs.Single(s => s.Name == "github");
        Assert.Equal("C:/work", github.Cwd);
        Assert.Equal(new List<string> { "gh", "serve" }, github.Args);
    }

    [Fact]
    public void Mcp_TimeoutObjectAndPerServerLegacyTimeoutMs()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "mcp": {
                "timeout": { "startup": 500, "catalog": 900, "execution": 700 },
                "servers": {
                  "a": { "type": "remote", "url": "http://a", "timeoutMs": 1200 },
                  "b": { "type": "remote", "url": "http://b", "timeoutMs": 1200, "timeout": { "execution": 2500 } }
                }
              }
            }
            """);

        var result = t.Load();
        var mcp = result.Config.Mcp!;
        Assert.Equal(500, mcp.Timeout.Startup);
        Assert.Equal(700, mcp.Timeout.Execution);
        Assert.Equal(900, mcp.Timeout.Catalog);

        var specs = McpManager.ResolveServers(result.Config, null, null);
        var a = specs.Single(s => s.Name == "a");
        Assert.Equal(1200, a.TimeoutMs);
        Assert.Equal(1200, a.StartupTimeoutMs);

        // New per-server timeout wins over legacy timeoutMs; unspecified startup falls back to mcp.timeout.
        var b = specs.Single(s => s.Name == "b");
        Assert.Equal(2500, b.TimeoutMs);
        Assert.Equal(500, b.StartupTimeoutMs);

        var direct = new WaitConfig
        {
            Mcp = new McpConfig
            {
                Timeout = new McpTimeoutConfig { Startup = 111, Execution = 222 },
                Servers = new Dictionary<string, McpServerConfig>
                {
                    ["x"] = new() { Type = "remote", Url = "http://x", Timeout = new McpTimeoutConfig { Startup = 333 } },
                },
            },
        };
        var specX = McpManager.ResolveServers(direct, null, null).Single();
        Assert.Equal(333, specX.StartupTimeoutMs);
        Assert.Equal(222, specX.TimeoutMs);
    }

    [Fact]
    public void Compaction_NewOpenCodeKeysMapToInternalFields()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "compaction": {
                "auto": true,
                "background": false,
                "buffer": "45%",
                "keep": { "tokens": 1234 },
                "reserved": 5000,
                "preserve_recent_tokens": 2222,
                "tail_turns": 3,
                "prune": true
              }
            }
            """);

        var result = t.Load();
        var c = result.Config.Compaction!;

        Assert.True(c.Auto);
        Assert.False(c.PreSummary);
        Assert.Equal(45, c.ReservePercent);
        Assert.Equal(2222, c.KeepRecentTokens);
        Assert.Equal(5000, c.ReserveMinTokens);
        Assert.Equal(690000, c.MaxTokens);
        Assert.Contains(result.Warnings, w => w.Contains("tail_turns", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("prune", StringComparison.Ordinal));
    }

    [Fact]
    public void Compaction_IntegerBufferMapsToReserveMinTokens_WithZeroPercent()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "compaction": {
                "buffer": 7000,
                "keep": { "tokens": 1000 }
              }
            }
            """);

        var c = t.Load().Config.Compaction!;
        Assert.Equal(7000, c.ReserveMinTokens);
        Assert.Equal(0, c.ReservePercent);
        Assert.Equal(1000, c.KeepRecentTokens);
    }

    [Fact]
    public void Compaction_LegacyKeysStillWork_ButWarn_AndNewKeysTakePrecedence()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "compaction": {
                "keepRecentTokens": 100,
                "keep": { "tokens": 300 },
                "reservePercent": 20,
                "reserveMinTokens": 4096,
                "maxTokens": 500000,
                "preSummary": true,
                "background": false,
                "preSummaryAtPercent": 0.7,
                "compactionInstructions": "be brief"
              }
            }
            """);

        var result = t.Load();
        var c = result.Config.Compaction!;

        Assert.Equal(300, c.KeepRecentTokens); // new keep.tokens wins over keepRecentTokens
        Assert.Equal(20, c.ReservePercent);
        Assert.Equal(4096, c.ReserveMinTokens);
        Assert.Equal(500000, c.MaxTokens);
        Assert.False(c.PreSummary); // new background wins over preSummary
        Assert.Equal(0.7, c.PreSummaryAtPercent);
        Assert.Equal("be brief", c.CompactionInstructions);

        Assert.Contains(result.Warnings, w => w.Contains("compaction.keepRecentTokens is deprecated", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("compaction.reservePercent is deprecated", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("compaction.reserveMinTokens is deprecated", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("compaction.maxTokens is deprecated", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("compaction.preSummary is deprecated", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("compaction.preSummaryAtPercent is deprecated", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("compaction.compactionInstructions is deprecated", StringComparison.Ordinal));
    }

    [Fact]
    public void Compaction_LegacyKeyInOneLayer_IsOverriddenByNewKeyInHigherLayer()
    {
        using var t = new TempEnv();
        t.WriteUser("""{ "compaction": { "keep": { "tokens": 900 } } }""");
        t.WriteProject("", """{ "compaction": { "keepRecentTokens": 100 } }""");

        // Higher layer (project) uses the old alias; it must still override the lower layer's new key.
        var c = t.Load().Config.Compaction!;
        Assert.Equal(100, c.KeepRecentTokens);
    }

    [Fact]
    public void ToolOutput_OpenCodeMaxLinesAndMaxBytesMapToDto()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "tool_output": {
                "max_lines": 3333,
                "max_bytes": 7777
              }
            }
            """);

        var result = t.Load();
        var toolOutput = result.Config.ToolOutput!;
        Assert.Equal(3333, toolOutput.MaxLines);
        Assert.Equal(7777, toolOutput.InlineMaxBytes);
        Assert.Equal(768, toolOutput.MaxLineChars);

        using var t2 = new TempEnv();
        t2.WriteProject("", "{}");
        var defaults = t2.Load().Config.ToolOutput!;
        Assert.Equal(2000, defaults.MaxLines);
        Assert.Equal(51200, defaults.InlineMaxBytes);
    }

    [Fact]
    public void FileSearchOrder_DirectFarToNear_ThenWaitFarToNear_ManagedHighest()
    {
        using var t = new TempEnv();
        t.WriteUser("""{ "model": "user-model", "compaction": { "maxTokens": 50 } }""");
        t.WriteProject("", """{ "model": "root-direct", "shell": "cmd", "compaction": { "maxTokens": 100 } }""", direct: true);
        t.WriteProject("", """{ "model": "root-wait", "compaction": { "maxTokens": 200 } }""");
        t.WriteProject("sub", """{ "model": "nested-direct", "compaction": { "maxTokens": 300 }, "tool_output": { "maxLineChars": 300 } }""", direct: true);
        t.WriteProject("sub", """{ "compaction": { "maxTokens": 400 }, "tool_output": { "maxLineChars": 400 } }""");

        var nestedCwd = Path.Combine(t.Cwd, "sub");
        var result = t.Load(cwd: nestedCwd);
        var c = result.Config;

        // Merge low -> high: user -> root direct -> nested direct -> root .wait -> nested .wait.
        Assert.Equal("root-wait", c.Model); // root .wait overrides nested direct
        Assert.Equal(400, c.Compaction!.MaxTokens);
        Assert.Equal(400, c.ToolOutput!.MaxLineChars);
        Assert.Equal("cmd", c.Shell!.Kind);

        Assert.Equal(
            ["project", "project", "project", "project", "user"],
            result.Sources.Select(s => s.Layer).ToArray());
        Assert.EndsWith(Path.Combine("sub", ".wait", "config.jsonc"), result.Sources[0].Path);
        Assert.EndsWith(Path.Combine("proj", ".wait", "config.jsonc"), result.Sources[1].Path);
        Assert.EndsWith(Path.Combine("sub", "wait.jsonc"), result.Sources[2].Path);
        Assert.EndsWith(Path.Combine("proj", "wait.jsonc"), result.Sources[3].Path);
        Assert.EndsWith(Path.Combine("home", ".config", "wait", "config.jsonc"), result.Sources[4].Path);

        // WAIT_MANAGED_CONFIG wins over everything when set and present.
        var managedPath = Path.Combine(t.Root, "managed.jsonc");
        File.WriteAllText(managedPath, """{ "model": "managed-model", "compaction": { "maxTokens": 999 } }""");
        t.Env["WAIT_MANAGED_CONFIG"] = managedPath;
        var managedResult = t.Load(cwd: nestedCwd);
        Assert.Equal("managed-model", managedResult.Config.Model);
        Assert.Equal(999, managedResult.Config.Compaction!.MaxTokens);
        Assert.Equal("managed", managedResult.Sources[0].Layer);
        Assert.Equal(managedPath, managedResult.Sources[0].Path);

        // Missing managed path produces a clear warning, not a crash.
        t.Env["WAIT_MANAGED_CONFIG"] = Path.Combine(t.Root, "absent.jsonc");
        var missing = t.Load(cwd: nestedCwd);
        Assert.Contains(missing.Warnings, w => w.Contains("managed config not found", StringComparison.Ordinal));
        Assert.Equal("root-wait", missing.Config.Model);
    }

    [Fact]
    public void Permissions_PipelineOrderAndHomeExpansion()
    {
        using var t = new TempEnv();
        t.WriteUser("""
            {
              "permissions": [
                { "action": "shell", "resource": "*", "effect": "ask" },
                { "action": "read", "resource": "~/.ssh/*", "effect": "deny" }
              ]
            }
            """);
        t.WriteProject("", """
            {
              "permissions": [
                { "action": "shell", "resource": "git *", "effect": "deny" }
              ]
            }
            """, direct: true);
        t.WriteProject("sub", """
            {
              "permissions": [
                { "action": "shell", "resource": "git status *", "effect": "allow" }
              ]
            }
            """, direct: true);
        t.WriteProject("sub", """
            {
              "agents": {
                "build": {
                  "permissions": [
                    { "action": "shell", "resource": "echo *", "effect": "deny" }
                  ]
                }
              },
              "permissions": [
                { "action": "shell", "resource": "rm *", "effect": "deny" }
              ]
            }
            """);

        var managedPath = Path.Combine(t.Root, "managed.jsonc");
        File.WriteAllText(managedPath, """
            {
              "permissions": [
                { "action": "shell", "resource": "secret *", "effect": "deny" }
              ]
            }
            """);

        var nestedCwd = Path.Combine(t.Cwd, "sub");
        var result = t.Load(cwd: nestedCwd, managed: managedPath);
        var engine = result.Permissions;

        // Base policy allows read defaults; user "shell * ask" overrides the base shell allow.
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", "README.md"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "ls"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("read", "config.env"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", "config.env.example"));

        // Project far (direct root): git * deny; project near direct: git status * allow (higher).
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "git status"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "git push"));
        // nested .wait: rm * deny.
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "rm -rf x"));
        // agent permissions beat project.
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "echo hi"));
        // managed is highest priority in v0.
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "secret token"));

        // ~ in read rule expanded to the injected home.
        var home = t.Home.Replace('\\', '/');
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("read", home + "/.ssh/id_rsa"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", home + "/docs/a"));

        // Config.Permissions order is low -> high: base(4), user(2), project direct far/near, project .wait, agent, managed.
        var rules = result.Config.Permissions!;
        Assert.Equal("*:*:allow", Format(rules[0]));
        Assert.Equal("read:*.env:ask", Format(rules[1]));
        var shellRules = rules.Where(r => r.Action == "shell").Select(Format).ToArray();
        Assert.Equal(
            ["shell:*:ask", "shell:git *:deny", "shell:git status *:allow", "shell:rm *:deny", "shell:echo *:deny", "shell:secret *:deny"],
            shellRules);
    }

    private static string Format(PermissionRuleConfig rule) => $"{rule.Action}:{rule.Resource}:{rule.Effect}";

    [Fact]
    public void Schema_ContainsOpenCodeV2Keys()
    {
        using var doc = JsonDocument.Parse(ConfigLoader.GenerateSchema());
        var root = doc.RootElement;
        var props = root.GetProperty("properties");

        var compaction = props.GetProperty("compaction").GetProperty("properties");
        foreach (var key in new[] { "auto", "background", "buffer", "keep", "reserved", "preserve_recent_tokens", "tail_turns", "prune" })
        {
            Assert.True(compaction.TryGetProperty(key, out _), $"compaction schema missing {key}");
        }

        var mcp = props.GetProperty("mcp").GetProperty("properties");
        Assert.Equal(JsonValueKind.Array, mcp.GetProperty("timeout").GetProperty("oneOf").ValueKind);

        var defs = root.GetProperty("$defs");
        var mcpServer = defs.GetProperty("mcpServer").GetProperty("properties");
        Assert.True(mcpServer.TryGetProperty("disabled", out _));
        Assert.True(mcpServer.TryGetProperty("timeout", out _));
        Assert.True(mcpServer.TryGetProperty("cwd", out _));

        var toolOutput = props.GetProperty("tool_output").GetProperty("properties");
        Assert.Equal(2000, toolOutput.GetProperty("max_lines").GetProperty("default").GetInt32());
        Assert.Equal(51200, toolOutput.GetProperty("max_bytes").GetProperty("default").GetInt32());

        var permissionRule = defs.GetProperty("permissionRule").GetProperty("properties");
        Assert.Contains("shell", permissionRule.GetProperty("action").GetProperty("examples").EnumerateArray().Select(e => e.GetString()));
    }
}
