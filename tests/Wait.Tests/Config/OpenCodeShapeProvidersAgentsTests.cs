using System.Text.Json;
using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Config;

public sealed class OpenCodeShapeProvidersAgentsTests
{
    private sealed class TempEnv : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "wait-oc-providers-agents-" + Guid.NewGuid().ToString("N"));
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

        public void WriteProject(string json, string subDir = "")
        {
            var dir = subDir.Length == 0 ? Cwd : Path.Combine(Cwd, subDir);
            Directory.CreateDirectory(Path.Combine(dir, ".wait"));
            File.WriteAllText(Path.Combine(dir, ".wait", "config.jsonc"), json);
        }

        public ConfigLoadResult Load(string? overlay = null, string? managed = null)
        {
            return ConfigLoader.Load(new ConfigLoadOptions(
                Cwd: Cwd,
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
    public void Provider_OpenCodeShape_OptionsEnvHeadersModelsVariantsCompatibility()
    {
        using var t = new TempEnv();
        t.Env["ACME_KEY"] = "sk-acme";
        t.WriteProject("""
            {
              "provider": {
                "acme": {
                  "npm": "@ai-sdk/openai-compatible",
                  "name": "Acme",
                  "api": "openai-completions",
                  "baseURL": "https://api.acme.test/v1/",
                  "options": {
                    "apiKey": "{env:ACME_KEY}",
                    "baseURL": "https://ignored-options.test/v1",
                    "headers": { "X-Option": "opt", "X-Both": "opt" },
                    "timeout": 45000
                  },
                  "headers": { "X-Both": "top", "X-Top": "top" },
                  "models": {
                    "gpt-x": {
                      "name": "GPT X",
                      "limit": { "context": 400000, "output": 128000 },
                      "toolCall": false,
                      "reasoning": true,
                      "variants": {
                        "low": { "effort": "low" },
                        "high": { "reasoningEffort": "high", "textVerbosity": "low" }
                      },
                      "options": { "temperature": 0.2, "includeReasoning": true },
                      "compatibility": {
                        "supportsStore": false,
                        "supportsDeveloperRole": false,
                        "supportsReasoningEffort": true,
                        "maxTokensField": "max_completion_tokens"
                      }
                    }
                  }
                }
              },
              "model": "acme/gpt-x"
            }
            """);

        var result = t.Load();

        var provider = result.Catalog.Providers["acme"];
        Assert.Equal("openai-completions", provider.Api);
        Assert.Equal("https://api.acme.test/v1", provider.BaseUrl);
        Assert.Equal("sk-acme", provider.ApiKey);
        Assert.Equal("@ai-sdk/openai-compatible", provider.Npm);
        Assert.Equal("Acme", provider.DisplayName);
        Assert.Equal(45000, provider.TimeoutMs);
        Assert.Equal("opt", provider.Headers!["X-Option"]);
        Assert.Equal("top", provider.Headers["X-Both"]);
        Assert.Equal("top", provider.Headers["X-Top"]);

        var model = Assert.Single(result.Catalog.Models);
        Assert.Equal("acme/gpt-x", model.Id);
        Assert.Equal("acme", model.Provider);
        Assert.Equal("openai-completions", model.Api);
        Assert.Equal("GPT X", model.Name);
        Assert.Equal(400000, model.ContextWindow);
        Assert.Equal(128000, model.MaxOutput);
        Assert.False(model.ToolCall);
        Assert.True(model.Reasoning);
        Assert.Equal("acme/gpt-x", result.Catalog.DefaultModelId);

        Assert.NotNull(model.Variants);
        Assert.Equal("low", model.Variants!["low"].Effort);
        Assert.Equal("high", model.Variants["high"].ReasoningEffort);
        Assert.Equal("low", model.Variants["high"].TextVerbosity);

        Assert.NotNull(model.Compatibility);
        Assert.False(model.Compatibility!.SupportsStore);
        Assert.False(model.Compatibility.SupportsDeveloperRole);
        Assert.True(model.Compatibility.SupportsReasoningEffort);
        Assert.Equal("max_completion_tokens", model.Compatibility.MaxTokensField);

        Assert.NotNull(model.Options);
        Assert.Equal(0.2, model.Options!["temperature"].GetDouble());
        Assert.True(model.Options["includeReasoning"].GetBoolean());

        // Normalized config keeps the flat model fields too (config dump stays legal).
        var configured = result.Config.Models!["acme/gpt-x"];
        Assert.Equal(400000, configured.ContextWindow);
        Assert.Equal(128000, configured.MaxOutput);
        Assert.Null(configured.Limit);

        Assert.DoesNotContain(result.Warnings, w => w.Contains("unknown top-level key", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("invalid", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Provider_LegacyShapesStillWork_ArrayModelsAndFlatFields()
    {
        using var t = new TempEnv();
        t.Env["LEGACY_KEY"] = "legacy-env";
        t.WriteProject("""
            {
              "providers": {
                "legacy": {
                  "api": "openai-responses",
                  "baseUrl": "http://127.0.0.1:1/v1/",
                  "auth": "none",
                  "apiKeyEnv": "LEGACY_KEY",
                  "headers": { "X-Legacy": "1" },
                  "models": [
                    {
                      "id": "m1",
                      "name": "M1",
                      "contextWindow": 64000,
                      "maxOutput": 4096,
                      "reasoning": true,
                      "toolCall": true
                    },
                    { "id": "legacy/m2" }
                  ]
                }
              },
              "models": { "legacy/m3": { "provider": "legacy", "name": "M3" } },
              "model": "legacy/m1"
            }
            """);

        var result = t.Load();

        Assert.Equal(
            ["legacy/m1", "legacy/m2", "legacy/m3"],
            result.Catalog.Models.Select(m => m.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        var provider = result.Catalog.Providers["legacy"];
        Assert.Equal("openai-responses", provider.Api);
        Assert.Equal("http://127.0.0.1:1/v1", provider.BaseUrl);
        Assert.Equal("none", provider.Auth);
        Assert.Equal("LEGACY_KEY", provider.ApiKeyEnv);
        Assert.Equal("1", provider.Headers!["X-Legacy"]);

        var m1 = result.Catalog.Find("legacy/m1")!;
        Assert.Equal("legacy", m1.Provider);
        Assert.Equal("M1", m1.Name);
        Assert.Equal(64000, m1.ContextWindow);
        Assert.Equal(4096, m1.MaxOutput);
        Assert.True(m1.Reasoning);
        Assert.True(m1.ToolCall);
        Assert.Null(m1.Variants);

        var m2 = result.Catalog.Find("m2")!;
        Assert.Equal("legacy/m2", m2.Id);
        Assert.Equal("legacy", m2.Provider);
        Assert.Equal(200000, m2.ContextWindow);
        Assert.Equal("legacy/m1", result.Catalog.DefaultModelId);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("unknown top-level key", StringComparison.Ordinal));
    }

    [Fact]
    public void Provider_EnvMissing_WarnsAndReplacesWithEmpty()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "provider": {
                "p": {
                  "options": { "apiKey": "{env:MISSING_PROVIDER_KEY}" }
                }
              }
            }
            """);

        var result = t.Load();
        Assert.Contains("env var not set: MISSING_PROVIDER_KEY", result.Warnings);
        Assert.Equal("", result.Catalog.Providers["p"].ApiKey);
    }

    [Fact]
    public void Agent_OpenCodeMap_HiddenDisableFiltered_VariantSaved_PermissionLayerOrder()
    {
        using var t = new TempEnv();
        var managed = Path.Combine(t.Root, "managed.jsonc");
        File.WriteAllText(managed, """
            {
              "permissions": [ { "action": "shell", "resource": "secret *", "effect": "deny" } ]
            }
            """);
        t.WriteProject("""
            {
              "default_agent": "build",
              "agent": {
                "build": {
                  "model": "p/b",
                  "prompt": "Build prompt",
                  "temperature": 0.3,
                  "tools": { "bash": false, "read": true },
                  "permission": [ { "action": "shell", "resource": "echo *", "effect": "deny" } ],
                  "mode": "primary",
                  "variant": "high",
                  "description": "Builder"
                },
                "hidden": { "hidden": true, "prompt": "Secret" },
                "off": { "disable": true, "prompt": "Disabled" },
                "helper": {
                  "mode": "subagent",
                  "permission": { "edit": "allow", "shell": { "git *": "ask" } }
                }
              },
              "permissions": [ { "action": "shell", "resource": "rm *", "effect": "deny" } ],
              "providers": { "p": {} },
              "models": { "p/b": {} }
            }
            """);

        var result = t.Load(managed: managed);
        var c = result.Config;

        // Hidden/disabled agents stay in the config for dumps but are excluded from the available list.
        Assert.Equal(4, c.Agents!.Count);
        Assert.Equal(["build", "helper"], c.AvailableAgents().Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());

        var build = c.Agents["build"];
        Assert.Equal("Build prompt", build.System);
        Assert.Equal("high", build.Variant);
        Assert.Equal("primary", build.Mode);
        Assert.Equal("Builder", build.Description);
        Assert.Equal(0.3, build.Temperature);
        Assert.Null(build.Tools);
        // OpenCode's bash tool switch is normalized to WAIT's shell tool name.
        Assert.False(build.ToolSwitches!["shell"]);
        Assert.True(build.ToolSwitches["read"]);
        Assert.Equal("echo *", Assert.Single(build.Permissions!).Resource);

        var helper = c.Agents["helper"];
        Assert.Equal("subagent", helper.Mode);
        Assert.Equal(
            ["edit:*:allow", "shell:git *:ask"],
            helper.Permissions!.Select(r => $"{r.Action}:{r.Resource}:{r.Effect}").ToArray());

        // Permission layer order: project (rm) -> active agent (echo) -> managed (secret).
        var shellRules = c.Permissions!.Where(r => r.Action == "shell")
            .Select(r => $"{r.Resource}:{r.Effect}").ToArray();
        Assert.Equal(["rm *:deny", "echo *:deny", "secret *:deny"], shellRules);
        Assert.Equal(PermissionEffect.Deny, result.Permissions.Evaluate("shell", "echo hi"));
        Assert.Equal(PermissionEffect.Deny, result.Permissions.Evaluate("shell", "secret token"));
        // helper is not the active agent, so its rules are not part of the engine.
        Assert.Equal(PermissionEffect.Allow, result.Permissions.Evaluate("shell", "git status"));

        // Active agent model participates in default model resolution.
        Assert.Equal("p/b", result.Catalog.DefaultModelId);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Agents_LegacyObjectAndArray_Warn_AndStillWork()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "agents": {
                "build": {
                  "system": "Legacy prompt",
                  "permissions": [ { "action": "shell", "resource": "ls *", "effect": "allow" } ],
                  "tools": ["read", "shell"]
                }
              },
              "providers": { "p": {} },
              "models": { "p/m": {} }
            }
            """);

        var legacy = t.Load();
        Assert.Contains(legacy.Warnings, w => w.Contains("agents is deprecated", StringComparison.Ordinal));
        Assert.Contains(legacy.Warnings, w => w.Contains("agent.build.system is deprecated", StringComparison.Ordinal));
        Assert.Contains(legacy.Warnings, w => w.Contains("agent.build.permissions is deprecated", StringComparison.Ordinal));
        Assert.Equal("Legacy prompt", legacy.Config.Agents!["build"].System);
        Assert.Equal(["read", "shell"], legacy.Config.Agents["build"].Tools);
        Assert.Equal(PermissionEffect.Allow, legacy.Permissions.Evaluate("shell", "ls -la"));
        // Base policy allows unmatched actions, so the agent rule only overrides where it matches.
        Assert.Equal(PermissionEffect.Allow, legacy.Permissions.Evaluate("shell", "git push"));

        using var t2 = new TempEnv();
        t2.WriteProject("""
            {
              "agents": [
                { "name": "build", "prompt": "Array prompt" },
                { "id": "plan" }
              ]
            }
            """);
        var array = t2.Load();
        Assert.Contains(array.Warnings, w => w.Contains("agent array form is deprecated", StringComparison.Ordinal));
        Assert.Equal(["build", "plan"], array.Config.Agents!.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.Equal("Array prompt", array.Config.Agents["build"].System);
    }

    [Fact]
    public void Agent_DisabledDefaultAgent_IsNotSelectedForModelOrPermissions()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "default_agent": "off",
              "agent": {
                "off": {
                  "disable": true,
                  "model": "p/off",
                  "permission": [ { "action": "shell", "resource": "*", "effect": "deny" } ]
                },
                "build": { "model": "p/build" }
              },
              "providers": { "p": {} },
              "models": { "p/off": {}, "p/build": {} }
            }
            """);

        var result = t.Load();
        Assert.Null(result.Catalog.DefaultModelId);
        Assert.Equal(PermissionEffect.Allow, result.Permissions.Evaluate("shell", "ls"));
        Assert.Equal(["build"], result.Config.AvailableAgents().Keys.ToArray());
    }

    [Fact]
    public void BadShapes_WarnButDoNotCrash()
    {
        using var t = new TempEnv();
        t.WriteProject("""
            {
              "provider": { "p": { "options": "bad", "models": 42 } },
              "agent": { "a": { "hidden": "yes", "permission": 7, "tools": "bad" } },
              "command": {
                "x": { "template": 123 },
                "y": "bad",
                "z": { "description": "no template" }
              },
              "skills": "bad",
              "instructions": { "bad": true },
              "models": { "p/m": { "limit": 5, "compatibility": "no", "variants": [], "contextWindow": "big" } }
            }
            """);

        var result = t.Load();
        Assert.NotNull(result.Config);
        Assert.NotNull(result.Config.Compaction);
        Assert.Empty(result.Config.Command!);
        Assert.Empty(result.Config.Skills!);
        Assert.Empty(result.Config.Instructions!);
        Assert.Contains(result.Warnings, w => w.Contains("providers.p.options", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("providers.p.models", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("agent.a.hidden", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("agent.a.permission", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("command.x", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("command.y", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("command.z", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("skills", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("instructions", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("models.p/m.contextWindow", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("models.p/m.compatibility", StringComparison.Ordinal));
    }

    [Fact]
    public void Schema_ContainsProvidersAgentsCommandsSkillsShapes()
    {
        using var doc = JsonDocument.Parse(ConfigLoader.GenerateSchema());
        var root = doc.RootElement;
        var props = root.GetProperty("properties");
        foreach (var key in new[] { "provider", "providers", "agent", "agents", "command", "commands", "skills", "skill", "instructions" })
        {
            Assert.True(props.TryGetProperty(key, out _), $"schema missing top-level {key}");
        }

        var defs = root.GetProperty("$defs");
        var provider = defs.GetProperty("provider").GetProperty("properties");
        Assert.True(provider.TryGetProperty("npm", out _));
        Assert.True(provider.TryGetProperty("options", out _));
        Assert.True(provider.TryGetProperty("models", out _));

        var model = defs.GetProperty("model").GetProperty("properties");
        foreach (var key in new[] { "limit", "variants", "compatibility", "toolCall", "reasoning", "options", "maxTokens" })
        {
            Assert.True(model.TryGetProperty(key, out _), $"model schema missing {key}");
        }

        var agent = defs.GetProperty("agent").GetProperty("properties");
        foreach (var key in new[] { "prompt", "temperature", "permission", "hidden", "disable", "variant", "tools" })
        {
            Assert.True(agent.TryGetProperty(key, out _), $"agent schema missing {key}");
        }

        var command = defs.GetProperty("command").GetProperty("properties");
        foreach (var key in new[] { "template", "description", "agent", "model", "subtask" })
        {
            Assert.True(command.TryGetProperty(key, out _), $"command schema missing {key}");
        }

        var skills = defs.GetProperty("skillsConfig").GetProperty("properties");
        foreach (var key in new[] { "paths", "disable", "enabled" })
        {
            Assert.True(skills.TryGetProperty(key, out _), $"skillsConfig schema missing {key}");
        }
    }
}
