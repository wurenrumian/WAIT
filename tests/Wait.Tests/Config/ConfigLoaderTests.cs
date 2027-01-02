using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Config;

public sealed class ConfigLoaderTests
{
    private sealed class TempEnv : IDisposable
    {
        public string Root { get; }
        public string Home { get; }
        public string Cwd { get; }
        public string OmpDir { get; }
        public Dictionary<string, string> Env { get; }

        public TempEnv()
        {
            Root = Path.Combine(Path.GetTempPath(), "wait-tests-" + Guid.NewGuid().ToString("N"));
            Home = Path.Combine(Root, "home");
            Cwd = Path.Combine(Root, "proj");
            OmpDir = Path.Combine(Root, "omp");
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

        public void WriteProject(string subDir, string jsonc)
        {
            var dir = subDir.Length == 0 ? Cwd : Path.Combine(Cwd, subDir);
            Directory.CreateDirectory(Path.Combine(dir, ".wait"));
            File.WriteAllText(Path.Combine(dir, ".wait", "config.jsonc"), jsonc);
        }

        public void WriteUser(string jsonc)
        {
            var dir = Path.Combine(Home, ".config", "wait");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "config.jsonc"), jsonc);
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
    public void SingleBadFieldInProjectConfig_DoesNotWipeUserLayer()
    {
        using var t = new TempEnv();
        t.WriteUser("""
            { "model": "user/model", "compaction": { "keepRecentTokens": 4242 } }
            """);
        t.WriteProject("", """
            { "model": "project/model", "tool_output": 123, "shell": "cmd" }
            """);

        var result = t.Load();

        Assert.Equal("project/model", result.Config.Model);
        Assert.Equal("cmd", result.Config.Shell!.Kind);
        Assert.Equal(4242, result.Config.Compaction!.KeepRecentTokens);
        Assert.Contains(result.Warnings, w => w.Contains("tool_output", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void StringOrListConverter_SkipsNonStringObject()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "mcp": {
                "servers": {
                  "one": {
                    "type": "local",
                    "command": ["node", { "bad": true }, ["nested", 1], "server.js"]
                  }
                }
              }
            }
            """);

        var result = t.Load();

        var server = result.Config.Mcp!.Servers!["one"];
        Assert.Equal(["node", "server.js"], server.Command);
    }

    [Fact]
    public void ShellConfigConverter_IsCaseInsensitive()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            { "shell": { "KIND": "pwsh", "Path": "pwsh.exe", "timeoutMS": 4321 } }
            """);

        var result = t.Load();

        Assert.Equal("pwsh", result.Config.Shell!.Kind);
        Assert.Equal("pwsh.exe", result.Config.Shell.Path);
        Assert.Equal(4321, result.Config.Shell.TimeoutMs);
    }

    [Fact]
    public void TryGetLong_RangeChecksDoublesInsteadOfOverflowing()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            { "compaction": { "keepRecentTokens": 1e30 } }
            """);

        var result = t.Load();

        Assert.Equal(20000, result.Config.Compaction!.KeepRecentTokens);
    }

    [Fact]
    public void AgentPermissionRules_AreNotMutatedInPlace()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "default_agent": "build",
              "agent": {
                "build": {
                  "permissions": [
                    { "action": "read", "resource": "~/secret/*", "effect": "deny" }
                  ]
                }
              }
            }
            """);

        var result = t.Load();

        var agentRule = result.Config.Agents!["build"].Permissions![0];
        Assert.Equal("~/secret/*", agentRule.Resource);
        Assert.Contains(result.Config.Permissions!, r =>
            r.Action == "read" && r.Resource.EndsWith("/secret/*", StringComparison.Ordinal) && r.Effect == "deny");
    }

    [Fact]
    public void Jsonc_CommentsAndTrailingCommas_Parsed()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              // line comment
              "model": "magpie/p1",
              "models": { "magpie/p1": {} },
              /* block comment */
              "compaction": {
                "auto": false,
                "keep": { "tokens": 1234 },
              },
            }
            """);

        var result = t.Load();

        Assert.Equal("magpie/p1", result.Config.Model);
        Assert.False(result.Config.Compaction!.Auto);
        Assert.Equal(1234, result.Config.Compaction.KeepRecentTokens);
        Assert.Empty(result.Warnings);
        var source = Assert.Single(result.Sources);
        Assert.Equal("project", source.Layer);
    }

    [Fact]
    public void EmptyAndCommentOnlyFiles_AreEmptyObjects()
    {
        using var t = new TempEnv();
        t.WriteProject("", "   \n\t\n");
        var result = t.Load();
        Assert.Null(result.Config.Model);
        Assert.Empty(result.Warnings);
        Assert.Equal(30000, result.Config.Mcp!.Timeout.Startup);
        Assert.Equal(30000, result.Config.Mcp.Timeout.Execution);

        using var t2 = new TempEnv();
        t2.WriteProject("", "// only a comment\n/* and a block */\n");
        var result2 = t2.Load();
        Assert.Null(result2.Config.Model);
        Assert.Empty(result2.Warnings);
        Assert.Single(result2.Sources);
    }

    [Fact]
    public void SyntaxError_OnlyWarnsAndSkipsLayer()
    {
        using var t = new TempEnv();
        t.WriteProject("", "{ \"model\": \"broken\", ");

        var result = t.Load();

        Assert.Null(result.Config.Model);
        Assert.Contains(result.Warnings, w => w.Contains("parse error", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(result.Config.Compaction);
        Assert.NotNull(result.Config.Shell);
        Assert.NotNull(result.Config.Permissions);
    }

    [Fact]
    public void Defaults_AllSectionsFilled_AndShellStringConverterWorks()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "shell": "cmd",
              "providers": { "p": {} },
              "models": { "p/x": {} }
            }
            """);

        var result = t.Load();
        var c = result.Config;

        Assert.Equal(30000, c.Mcp!.Timeout.Startup);
        Assert.Equal(30000, c.Mcp.Timeout.Execution);
        Assert.Null(c.Mcp.Timeout.Catalog);
        Assert.NotNull(c.Mcp.Servers);
        Assert.True(c.Compaction!.Auto);
        Assert.Equal(20000, c.Compaction.KeepRecentTokens);
        Assert.Equal(15, c.Compaction.ReservePercent);
        Assert.Equal(16384, c.Compaction.ReserveMinTokens);
        Assert.Equal(690000, c.Compaction.MaxTokens);
        Assert.Equal("cmd", c.Shell!.Kind);
        Assert.Equal(120000, c.Shell.TimeoutMs);

        Assert.Equal(2000, c.ToolOutput!.MaxLines);
        Assert.Equal(768, c.ToolOutput.MaxLineChars);
        Assert.Equal(51200, c.ToolOutput.InlineMaxBytes);
        Assert.Equal(20480, c.ToolOutput.HeadBytes);
        Assert.Equal(20480, c.ToolOutput.TailBytes);
        Assert.Equal(500, c.ToolOutput.TailLines);
        Assert.Equal(2000, c.ToolOutput.ReadDefaultLimit);
        Assert.Equal(51200, c.ToolOutput.ReadMaxPageBytes);
        Assert.Equal(2000, c.ToolOutput.ReadMaxLineChars);
        Assert.Equal(100, c.ToolOutput.GlobLimit);
        Assert.Equal(100, c.ToolOutput.GrepLimit);

        Assert.False(c.Images!.NoAutoResize);
        Assert.Equal(1568, c.Images.MaxDimension);
        Assert.Equal(524288, c.Images.MaxBytes);
        Assert.Equal(0.25, c.Images.EvictionStep);

        Assert.Null(c.CodeMode!.Enabled);
        Assert.Equal("jint", c.CodeMode.Engine);
        Assert.Equal("mcp", c.CodeMode.Targets);
        Assert.Equal(30000, c.CodeMode.TimeoutMs);
        Assert.Equal(64, c.CodeMode.MemoryLimitMb);
        Assert.Equal(4000, c.CodeMode.MaxOutputTokens);
        Assert.Equal(12, c.CodeMode.MaxDirectToolsPerServer);
        Assert.Equal(8000, c.CodeMode.MaxDirectSchemaTokens);

        Assert.NotNull(c.Instructions);
        Assert.NotNull(c.Skills);
        Assert.NotNull(c.Commands);
        Assert.NotNull(c.Permissions);
        Assert.NotNull(c.Agents);

        var provider = Assert.Single(result.Catalog.Providers.Values);
        Assert.Equal("openai-completions", provider.Api);
        var model = Assert.Single(result.Catalog.Models);
        Assert.Equal("p/x", model.Id);
        Assert.Equal("p/x", model.Name);
        Assert.Equal("p", model.Provider);
        Assert.Equal("openai-completions", model.Api);
        Assert.Equal(200000, model.ContextWindow);
        Assert.Equal(8192, model.MaxOutput);
        Assert.False(model.Reasoning);
        Assert.Null(model.Vision);
        Assert.Empty(model.ThinkingEfforts);
    }

    [Fact]
    public void DeepMerge_ArrayReplace_PermissionsLowToHigh_EndToEnd()
    {
        using var t = new TempEnv();
        var nested = Path.Combine(t.Cwd, "sub", "leaf");
        Directory.CreateDirectory(nested);

        // Far project layer (root/.wait/config.jsonc) vs near layer (sub/.wait).
        Directory.CreateDirectory(Path.Combine(t.Cwd, ".wait"));
        File.WriteAllText(Path.Combine(t.Cwd, ".wait", "config.jsonc"), """
            {
              "permissions": [ { "action": "shell", "resource": "rm -rf*", "effect": "deny" } ],
              "instructions": ["far.md"],
              "shell": "cmd",
              "compaction": { "reservePercent": 20 },
              "agents": { "build": { "permissions": [ { "action": "read", "resource": "**", "effect": "allow" } ] } }
            }
            """);

        Directory.CreateDirectory(Path.Combine(t.Cwd, "sub", ".wait"));
        File.WriteAllText(Path.Combine(t.Cwd, "sub", ".wait", "config.jsonc"), """
            {
              "permissions": [ { "action": "shell", "resource": "dotnet test*", "effect": "allow" } ],
              "instructions": ["near.md"],
              "agents": { "build": { "permissions": [ { "action": "edit", "resource": "src/**", "effect": "allow" } ] } }
            }
            """);

        t.WriteUser("""
            {
              "permissions": [ { "action": "shell", "resource": "**", "effect": "ask" } ],
              "instructions": ["user.md"],
              "compaction": { "keepRecentTokens": 111 },
              "agents": {
                "build": {
                  "description": "user-build",
                  "permissions": [ { "action": "edit", "resource": "**", "effect": "ask" } ]
                }
              }
            }
            """);

        var managed = Path.Combine(t.Root, "managed.jsonc");
        File.WriteAllText(managed, """
            {
              "permissions": [ { "action": "shell", "resource": "secret*", "effect": "deny" } ],
              "compaction": { "maxTokens": 500000 }
            }
            """);

        var result = t.Load(cwd: nested, managed: managed);
        var c = result.Config;

        // Deep merge object fields.
        Assert.Equal(500000, c.Compaction!.MaxTokens);
        Assert.Equal(111, c.Compaction.KeepRecentTokens);
        Assert.Equal(20, c.Compaction.ReservePercent);
        Assert.True(c.Compaction.Auto);

        // Array replaced by nearest layer.
        Assert.Equal(["near.md"], c.Instructions);
        Assert.Equal("cmd", c.Shell!.Kind);
        Assert.Equal("user-build", c.Agents!["build"].Description);

        // Layer order: managed, project near, project far, user.
        Assert.Equal(["managed", "project", "project", "user"], result.Sources.Select(s => s.Layer));
        Assert.Contains("sub", result.Sources[1].Path);
        Assert.EndsWith(Path.Combine("proj", ".wait", "config.jsonc"), result.Sources[2].Path);

        // Final permissions (low -> high): base policy, user, project far, project near,
        // agent (merged user -> far -> near), managed.
        var effects = c.Permissions!.Select(p => $"{p.Action}:{p.Resource}:{p.Effect}").ToArray();
        Assert.Equal(11, effects.Length);
        Assert.Equal("*:*:allow", effects[0]);
        Assert.Equal("read:*.env:ask", effects[1]);
        Assert.Equal("read:*.env.*:ask", effects[2]);
        Assert.Equal("read:*.env.example:allow", effects[3]);
        Assert.Equal("shell:**:ask", effects[4]);
        Assert.Equal("shell:rm -rf*:deny", effects[5]);
        Assert.Equal("shell:dotnet test*:allow", effects[6]);
        Assert.Equal("edit:**:ask", effects[7]);
        Assert.Equal("read:**:allow", effects[8]);
        Assert.Equal("edit:src/**:allow", effects[9]);
        Assert.Equal("shell:secret*:deny", effects[10]);

        // End-to-end last-match-wins: later (higher priority) rules override earlier ones.
        var engine = result.Permissions;
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "dotnet test --no-build"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "rm -rf /tmp/x"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "secret do"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("edit", "src/Program.cs"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("edit", "docs/a.md"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "git push"));
        // Base policy: env example/plain allow; the merged agent rule "read ** allow" overrides the
        // base-policy "*.env ask" for this config.
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", "app.env"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", "app.env.example"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", "README.md"));
    }

    [Fact]
    public void DefaultAgent_SwitchesActiveAgentPermissionsAndModel()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "default_agent": "plan",
              "agents": {
                "build": {
                  "model": "p/build",
                  "permissions": [ { "action": "shell", "resource": "**", "effect": "allow" } ]
                },
                "plan": {
                  "model": "p/plan",
                  "permissions": [ { "action": "shell", "resource": "**", "effect": "deny" } ]
                }
              },
              "models": { "p/build": {}, "p/plan": {} },
              "providers": { "p": {} }
            }
            """);

        var planResult = t.Load();
        var planRule = planResult.Config.Permissions![^1];
        Assert.Equal("shell:**:deny", $"{planRule.Action}:{planRule.Resource}:{planRule.Effect}");
        Assert.Equal(PermissionEffect.Deny, planResult.Permissions.Evaluate("shell", "ls"));
        Assert.Equal("p/plan", planResult.Catalog.DefaultModelId);

        // No default_agent -> agents["build"] is active.
        using var t2 = new TempEnv();
        t2.WriteProject("", """
            {
              "agents": {
                "build": {
                  "model": "p/build",
                  "permissions": [ { "action": "shell", "resource": "**", "effect": "allow" } ]
                },
                "plan": {
                  "model": "p/plan",
                  "permissions": [ { "action": "shell", "resource": "**", "effect": "deny" } ]
                }
              },
              "models": { "p/build": {}, "p/plan": {} },
              "providers": { "p": {} }
            }
            """);

        var buildResult = t2.Load();
        Assert.Equal(PermissionEffect.Allow, buildResult.Permissions.Evaluate("shell", "ls"));
        Assert.Equal("p/build", buildResult.Catalog.DefaultModelId);
    }

    [Fact]
    public void UnknownTopLevelKeys_Warn_IgnoredKeysDoNot()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "lsp": {},
              "theme": "dark",
              "share": "disabled",
              "bogus_key": true
            }
            """);

        var result = t.Load();

        Assert.Contains("unknown top-level key: bogus_key", result.Warnings);
        Assert.Contains("unknown top-level key: lsp", result.Warnings);
        Assert.Contains("unknown top-level key: theme", result.Warnings);
        Assert.Contains("unknown top-level key: share", result.Warnings);
    }

    [Fact]
    public void EnvInterpolation_ReplacesSetAndWarnsOnUnset()
    {
        using var t = new TempEnv();
        t.Env["MY_TOKEN"] = "abc123";
        t.Env["API_KEY"] = "sk-secret";
        t.WriteProject("", """
            {
              "mcp": {
                "servers": {
                  "gh": {
                    "type": "local",
                    "command": ["tool", "{env:MISSING_VAR}"],
                    "environment": { "TOKEN": "{env:MY_TOKEN}" }
                  }
                }
              },
              "providers": {
                "p": { "apiKey": "{env:API_KEY}", "baseUrl": "http://localhost:1/v1/{env:MY_TOKEN}/" }
              }
            }
            """);

        var result = t.Load();
        var gh = result.Config.Mcp!.Servers!["gh"];
        Assert.Equal("tool", gh.Command![0]);
        Assert.Equal("", gh.Command[1]);
        Assert.Equal("abc123", gh.Environment!["TOKEN"]);

        var provider = result.Catalog.Providers["p"];
        Assert.Equal("sk-secret", provider.ApiKey);
        Assert.Equal("http://localhost:1/v1/abc123", provider.BaseUrl);

        Assert.Contains("env var not set: MISSING_VAR", result.Warnings);
    }

    [Fact]
    public void EnvOverride_WaitModel_OverridesAndResolvesCatalog()
    {
        using var t = new TempEnv();
        t.Env["WAIT_MODEL"] = "p/override";
        t.WriteProject("", """
            {
              "model": "p/configured",
              "providers": { "p": {} },
              "models": { "p/configured": {}, "p/override": { "name": "Override" } }
            }
            """);

        var result = t.Load();

        Assert.Equal("p/override", result.Config.Model);
        Assert.Equal("p/override", result.Catalog.DefaultModelId);
        Assert.Equal("Override", result.Catalog.Find("p/override")!.Name);
    }

    [Fact]
    public void OverlayMissing_ProducesWarning_AndOverlayWinsProject()
    {
        using var t = new TempEnv();
        t.WriteProject("", """{ "model": "p/project", "providers": { "p": {} }, "models": { "p/project": {}, "p/overlay": {} } }""");

        var missing = t.Load(overlay: Path.Combine(t.Root, "absent.jsonc"));
        Assert.Contains(missing.Warnings, w => w.Contains("overlay config not found"));
        Assert.Equal("p/project", missing.Config.Model);

        var overlay = Path.Combine(t.Root, "overlay.jsonc");
        File.WriteAllText(overlay, """{ "model": "p/overlay" }""");
        var result = t.Load(overlay: overlay);
        Assert.Equal("p/overlay", result.Config.Model);
        Assert.Equal("overlay", result.Sources[0].Layer);
        Assert.Equal("project", result.Sources[1].Layer);
    }

    [Fact]
    public void OmpCompat_ImportedReadOnly_ConfigOverridesSameName()
    {
        using var t = new TempEnv();
        File.WriteAllText(Path.Combine(t.OmpDir, "models.yml"), """
            providers:
              magpie:
                api: openai-completions
                auth: none
                baseUrl: http://127.0.0.1:3425/v1
                compat:
                  promptCacheSessionHeader: x-session-affinity
                models:
                  - contextWindow: 1048576
                    id: auto/deepseek-v4.1-flash
                    input:
                      - text
                      - image
                    maxTokens: 393216
                    name: DeepSeek V4.1 Flash
                    reasoning: true
                    thinking:
                      efforts:
                        - low
                        - high
                        - max
                      mode: effort
                  - contextWindow: 922000
                    id: auto/gpt-6.3-astra
                    maxTokens: 128000
                    name: GPT-6.3 Astra
            """);
        File.WriteAllText(Path.Combine(t.OmpDir, "config.yml"), """
            modelRoles:
              default: magpie/auto/gpt-6.3-astra
            """);

        t.WriteProject("", """
            {
              "models": { "magpie/auto/deepseek-v4.1-flash": { "name": "Custom Flash" } },
              "providers": { "magpie": { "baseURL": "http://127.0.0.1:9999/v1/" } }
            }
            """);

        var modelsPath = Path.Combine(t.OmpDir, "models.yml");
        var configPath = Path.Combine(t.OmpDir, "config.yml");
        var modelsBefore = File.ReadAllText(modelsPath);
        var configBefore = File.ReadAllText(configPath);
        var modelsWriteBefore = File.GetLastWriteTimeUtc(modelsPath);
        var configWriteBefore = File.GetLastWriteTimeUtc(configPath);

        var result = t.Load();
        var c = result.Config;

        // Config fields override compat for the same model/provider; missing fields inherited.
        Assert.Equal("Custom Flash", c.Models!["magpie/auto/deepseek-v4.1-flash"].Name);
        Assert.Equal("openai-completions", c.Models["magpie/auto/deepseek-v4.1-flash"].Api);
        Assert.Equal(1048576, c.Models["magpie/auto/deepseek-v4.1-flash"].ContextWindow);
        Assert.Equal("http://127.0.0.1:9999/v1/", c.Providers!["magpie"].BaseUrl);

        // Catalog resolution.
        var provider = result.Catalog.Providers["magpie"];
        Assert.Equal("openai-completions", provider.Api);
        Assert.Equal("http://127.0.0.1:9999/v1", provider.BaseUrl);
        Assert.Equal("none", provider.Auth);
        Assert.Equal("x-session-affinity", provider.PromptCacheSessionHeader);

        var flash = result.Catalog.Find("magpie/auto/deepseek-v4.1-flash")!;
        Assert.Equal("Custom Flash", flash.Name);
        Assert.Equal("magpie", flash.Provider);
        Assert.Equal("openai-completions", flash.Api);
        Assert.Equal(1048576, flash.ContextWindow);
        Assert.Equal(393216, flash.MaxOutput);
        Assert.True(flash.Vision);
        Assert.True(flash.Reasoning);
        Assert.Equal(["low", "high", "max"], flash.ThinkingEfforts);

        var astra = result.Catalog.Find("magpie/auto/gpt-6.3-astra")!;
        Assert.Equal("openai-completions", astra.Api);
        Assert.Equal("magpie/auto/gpt-6.3-astra", result.Catalog.DefaultModelId);

        // Read-only guarantee: files untouched, no extra files written.
        Assert.Equal(modelsBefore, File.ReadAllText(modelsPath));
        Assert.Equal(configBefore, File.ReadAllText(configPath));
        Assert.Equal(modelsWriteBefore, File.GetLastWriteTimeUtc(modelsPath));
        Assert.Equal(configWriteBefore, File.GetLastWriteTimeUtc(configPath));
        Assert.Equal(2, Directory.GetFiles(t.OmpDir).Length);
    }

    [Fact]
    public void GenerateSchema_IsValidJsonCoveringTopLevelKeys()
    {
        var schema = ConfigLoader.GenerateSchema();
        using var doc = System.Text.Json.JsonDocument.Parse(schema);
        var props = doc.RootElement.GetProperty("properties");
        foreach (var key in new[]
                 {
                     "$schema", "model", "default_agent", "agent", "agents", "permissions", "mcp", "compaction",
                     "instructions", "skills", "skill", "command", "commands", "shell", "tool_output", "images", "codeMode",
                     "provider", "providers", "models", "websearch", "sessions", "context", "runtime", "retry",
                 })
        {
            Assert.True(props.TryGetProperty(key, out _), $"schema missing {key}");
        }

        var compactionProps = props.GetProperty("compaction").GetProperty("properties");
        foreach (var key in new[] { "agentCompactMinRatio", "cooldownSteps", "summaryMaxTokens", "idle" })
        {
            Assert.True(compactionProps.TryGetProperty(key, out _), $"schema missing compaction.{key}");
        }

        Assert.True(props.GetProperty("mcp").GetProperty("properties").TryGetProperty("idleTimeoutMs", out _));
    }

    [Fact]
    public void WaitExtensionKnobs_ParsedWithConfiguredValues()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "compaction": {
                "agentCompactMinRatio": 0.75,
                "cooldownSteps": 5,
                "idle": { "thresholdTokens": 150000, "afterSeconds": 120 },
                "summaryMaxTokens": 4096
              },
              "context": { "reduction": { "minSavingTokens": 12000, "protectRecentTokens": 30000, "cacheTtlSeconds": 90 } },
              "runtime": { "maxToolSteps": 12, "maxRequestImages": 3, "incompleteRecoveries": 2, "shutdownTimeoutMs": 5000 },
              "retry": { "attempts": 2, "maxDelayMs": 5000 },
              "mcp": { "idleTimeoutMs": 0 }
            }
            """);

        var result = t.Load();

        Assert.Empty(result.Warnings);
        Assert.Equal(0.75, result.Config.Compaction!.AgentCompactMinRatio);
        Assert.Equal(5, result.Config.Compaction.CooldownSteps);
        Assert.Equal(150000, result.Config.Compaction.IdleThresholdTokens);
        Assert.Equal(120, result.Config.Compaction.IdleAfterSeconds);
        Assert.Equal(4096, result.Config.Compaction.SummaryMaxTokens);
        Assert.Equal(12000, result.Config.Context!.Reduction!.MinSavingTokens);
        Assert.Equal(30000, result.Config.Context.Reduction.ProtectRecentTokens);
        Assert.Equal(90, result.Config.Context.Reduction.CacheTtlSeconds);
        Assert.Equal(12, result.Config.Runtime!.MaxToolSteps);
        Assert.Equal(3, result.Config.Runtime.MaxRequestImages);
        Assert.Equal(2, result.Config.Runtime.IncompleteRecoveries);
        Assert.Equal(5000, result.Config.Runtime.ShutdownTimeoutMs);
        Assert.Equal(2, result.Config.Retry!.Attempts);
        Assert.Equal(5000, result.Config.Retry.MaxDelayMs);
        Assert.Equal(0, result.Config.Mcp!.IdleTimeoutMs);
    }

    [Fact]
    public void WaitExtensionKnobs_AreClamped_AndInvalidTypesWarn()
    {
        using var t = new TempEnv();
        t.WriteProject("", """
            {
              "compaction": { "agentCompactMinRatio": 5, "cooldownSteps": -4, "idle": { "thresholdTokens": -1, "afterSeconds": -2 }, "summaryMaxTokens": 0 },
              "context": { "reduction": { "minSavingTokens": -9 } },
              "runtime": { "maxToolSteps": -5, "maxRequestImages": -1, "incompleteRecoveries": -1, "shutdownTimeoutMs": 50 },
              "retry": { "attempts": 99, "maxDelayMs": -5 }
            }
            """);

        var result = t.Load();

        Assert.Equal(1, result.Config.Compaction!.AgentCompactMinRatio);
        Assert.Equal(0, result.Config.Compaction.CooldownSteps);
        Assert.Equal(0, result.Config.Compaction.IdleThresholdTokens);
        Assert.Equal(0, result.Config.Compaction.IdleAfterSeconds);
        Assert.Equal(1, result.Config.Compaction.SummaryMaxTokens);
        Assert.Equal(0, result.Config.Context!.Reduction!.MinSavingTokens);
        Assert.Equal(0, result.Config.Runtime!.MaxToolSteps);
        Assert.Equal(0, result.Config.Runtime.MaxRequestImages);
        Assert.Equal(0, result.Config.Runtime.IncompleteRecoveries);
        Assert.Equal(100, result.Config.Runtime.ShutdownTimeoutMs);
        Assert.Equal(10, result.Config.Retry!.Attempts);
        Assert.Equal(0, result.Config.Retry.MaxDelayMs);

        using var t2 = new TempEnv();
        t2.WriteProject("", """
            {
              "compaction": { "cooldownSteps": "fast", "idle": "nope" },
              "runtime": { "maxToolSteps": "many" },
              "retry": [],
              "context": { "reduction": { "cacheTtlSeconds": "long" } }
            }
            """);

        var invalid = t2.Load();

        Assert.Contains(invalid.Warnings, w => w.Contains("invalid compaction.cooldownSteps", StringComparison.Ordinal));
        Assert.Contains(invalid.Warnings, w => w.Contains("invalid compaction.idle", StringComparison.Ordinal));
        Assert.Contains(invalid.Warnings, w => w.Contains("invalid runtime.maxToolSteps", StringComparison.Ordinal));
        Assert.Contains(invalid.Warnings, w => w.Contains("invalid retry", StringComparison.Ordinal));
        Assert.Contains(invalid.Warnings, w => w.Contains("invalid context.reduction.cacheTtlSeconds", StringComparison.Ordinal));
        Assert.Equal(3, invalid.Config.Compaction!.CooldownSteps);
        Assert.Equal(200_000, invalid.Config.Compaction.IdleThresholdTokens);
        Assert.Equal(0, invalid.Config.Runtime!.MaxToolSteps);
        Assert.Equal(3, invalid.Config.Retry!.Attempts);
        Assert.Equal(300, invalid.Config.Context!.Reduction!.CacheTtlSeconds);
    }

    [Fact]
    public void WaitExtensionKnobs_LowerLayerFillsGapsAfterInvalidHigherLayerValue()
    {
        using var t = new TempEnv();
        t.WriteUser("""{ "runtime": { "maxToolSteps": 20 }, "retry": { "attempts": 4 } }""");
        t.WriteProject("", """{ "runtime": { "maxToolSteps": "many" } }""");

        var result = t.Load();

        Assert.Contains(result.Warnings, w => w.Contains("invalid runtime.maxToolSteps", StringComparison.Ordinal));
        Assert.Equal(20, result.Config.Runtime!.MaxToolSteps);
        Assert.Equal(4, result.Config.Retry!.Attempts);
    }
}
