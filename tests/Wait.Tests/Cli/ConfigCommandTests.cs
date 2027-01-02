using System.Text.Json;
using Wait.Cli.Cli;
using Xunit;

namespace Wait.Tests.Cli;

public sealed class ConfigCommandTests
{
    private static (string Cwd, string Overlay) PrepareProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "wait-cmd-tests-" + Guid.NewGuid().ToString("N"));
        var cwd = Path.Combine(root, "proj");
        Directory.CreateDirectory(Path.Combine(cwd, ".wait"));
        File.WriteAllText(Path.Combine(cwd, ".wait", "config.jsonc"), """
            {
              // project config
              "model": "p/project",
              "providers": { "p": { "baseUrl": "http://127.0.0.1:1/v1" } },
              "models": { "p/project": {}, "p/overlay": { "name": "Overlay Model" } },
            }
            """);
        var overlay = Path.Combine(root, "overlay.jsonc");
        File.WriteAllText(overlay, """{ "model": "p/overlay" }""");
        return (cwd, overlay);
    }

    [Fact]
    public void DumpJson_OutputsParsableSourcesConfigCatalog()
    {
        var (cwd, overlay) = PrepareProject();
        try
        {
            var sw = new StringWriter();
            var exit = ConfigCommand.Run(["dump", "--json", "--cwd", cwd, "--config", overlay], sw);
            Assert.Equal(0, exit);

            using var doc = JsonDocument.Parse(sw.ToString());
            var root = doc.RootElement;
            Assert.True(root.TryGetProperty("sources", out var sources));
            Assert.Equal(JsonValueKind.Array, sources.ValueKind);
            Assert.Contains(sources.EnumerateArray(), s => s.GetProperty("path").GetString() == overlay);
            Assert.Contains(sources.EnumerateArray(), s =>
                s.GetProperty("path").GetString()!.EndsWith(Path.Combine(".wait", "config.jsonc"), StringComparison.Ordinal));
            Assert.True(root.TryGetProperty("warnings", out var warnings));
            Assert.Equal(JsonValueKind.Array, warnings.ValueKind);

            var config = root.GetProperty("config");
            if (Environment.GetEnvironmentVariable("WAIT_MODEL") is null)
            {
                Assert.Equal("p/overlay", config.GetProperty("model").GetString());
            }

            var catalog = root.GetProperty("catalog");
            Assert.True(catalog.TryGetProperty("defaultModelId", out _));
            var models = catalog.GetProperty("models");
            Assert.Contains(models.EnumerateArray(), m => m.GetProperty("id").GetString() == "p/overlay");
            var providers = catalog.GetProperty("providers");
            Assert.Contains(providers.EnumerateArray(), p => p.GetProperty("name").GetString() == "p");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(cwd)!, recursive: true);
        }
    }

    [Fact]
    public void DumpJson_OpenCodeShapeConfig_IsParsableAndKeepsNewFields()
    {
        var root = Path.Combine(Path.GetTempPath(), "wait-cmd-oc-" + Guid.NewGuid().ToString("N"));
        var cwd = Path.Combine(root, "proj");
        Directory.CreateDirectory(Path.Combine(cwd, ".wait"));
        File.WriteAllText(Path.Combine(cwd, ".wait", "config.jsonc"), """
            {
              "provider": {
                "p": {
                  "baseURL": "http://127.0.0.1:1/v1",
                  "models": {
                    "m": {
                      "name": "M",
                      "limit": { "context": 100000, "output": 4096 },
                      "options": { "temperature": 0.5 },
                      "variants": { "high": { "effort": "high" } }
                    }
                  }
                }
              },
              "model": "p/m",
              "agent": { "build": { "prompt": "P", "variant": "high", "hidden": false } },
              "command": { "review": { "template": "Review $ARGUMENTS" } },
              "skills": { "paths": [], "disable": false },
              "instructions": ["docs/*.md"]
            }
            """);
        try
        {
            var sw = new StringWriter();
            var exit = ConfigCommand.Run(["dump", "--json", "--cwd", cwd], sw);
            Assert.Equal(0, exit);

            using var doc = JsonDocument.Parse(sw.ToString());
            var rootEl = doc.RootElement;
            var config = rootEl.GetProperty("config");
            Assert.Equal("p/m", config.GetProperty("model").GetString());
            Assert.True(config.GetProperty("agents").TryGetProperty("build", out _));
            Assert.Equal("Review $ARGUMENTS", config.GetProperty("command").GetProperty("review").GetProperty("template").GetString());
            Assert.Equal(JsonValueKind.Array, config.GetProperty("skills").ValueKind);
            Assert.Equal("docs/*.md", config.GetProperty("instructions")[0].GetString());

            var catalog = rootEl.GetProperty("catalog");
            if (Environment.GetEnvironmentVariable("WAIT_MODEL") is null)
            {
                Assert.Equal("p/m", catalog.GetProperty("defaultModelId").GetString());
            }

            var model = catalog.GetProperty("models").EnumerateArray()
                .Single(m => m.GetProperty("id").GetString() == "p/m");
            Assert.Equal(100000, model.GetProperty("contextWindow").GetInt64());
            Assert.Equal(4096, model.GetProperty("maxOutput").GetInt64());
            Assert.Equal(0.5, model.GetProperty("options").GetProperty("temperature").GetDouble());
            Assert.Equal("high", model.GetProperty("variants").GetProperty("high").GetProperty("effort").GetString());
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
    public void DumpHuman_ContainsSourcesWarningsAndConfig()
    {
        var (cwd, overlay) = PrepareProject();
        try
        {
            var sw = new StringWriter();
            var exit = ConfigCommand.Run(["dump", "--cwd", cwd, "--config", overlay], sw);
            Assert.Equal(0, exit);
            var text = sw.ToString();
            Assert.Contains("sources:", text);
            Assert.Contains(overlay, text);
            Assert.Contains("warnings:", text);
            Assert.Contains("config:", text);
            Assert.Contains("\"shell\"", text);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(cwd)!, recursive: true);
        }
    }

    [Fact]
    public void Dump_MasksApiKeysCredentialHeadersAndEnvironment()
    {
        var root = Path.Combine(Path.GetTempPath(), "wait-cmd-secrets-" + Guid.NewGuid().ToString("N"));
        var cwd = Path.Combine(root, "proj");
        Directory.CreateDirectory(Path.Combine(cwd, ".wait"));
        File.WriteAllText(Path.Combine(cwd, ".wait", "config.jsonc"), """
            {
              "model": "p/m",
              "providers": {
                "p": {
                  "baseUrl": "http://127.0.0.1:1/v1",
                  "apiKey": "sk-plain-secret",
                  "headers": { "Authorization": "Bearer top-secret", "X-Custom": "visible" }
                }
              },
              "models": { "p/m": {} },
              "websearch": { "enabled": false, "apiKey": "search-secret" },
              "mcp": {
                "servers": {
                  "s": {
                    "type": "remote",
                    "url": "http://127.0.0.1:1/mcp",
                    "headers": { "X-Api-Key": "mcp-header-secret" },
                    "environment": { "GITHUB_TOKEN": "ghp_secret", "MODE": "dev" }
                  }
                }
              }
            }
            """);
        try
        {
            var jsonOut = new StringWriter();
            Assert.Equal(0, ConfigCommand.Run(["dump", "--json", "--cwd", cwd], jsonOut));
            var json = jsonOut.ToString();
            Assert.DoesNotContain("sk-plain-secret", json);
            Assert.DoesNotContain("top-secret", json);
            Assert.DoesNotContain("search-secret", json);
            Assert.DoesNotContain("mcp-header-secret", json);
            Assert.DoesNotContain("ghp_secret", json);
            Assert.Contains("\"***\"", json);
            Assert.Contains("visible", json);
            Assert.Contains("dev", json);

            using var doc = JsonDocument.Parse(json);
            var dump = doc.RootElement;
            Assert.Equal("***", dump.GetProperty("config").GetProperty("providers").GetProperty("p").GetProperty("apiKey").GetString());
            var provider = dump.GetProperty("catalog").GetProperty("providers").EnumerateArray()
                .Single(p => p.GetProperty("name").GetString() == "p");
            Assert.Equal("***", provider.GetProperty("apiKey").GetString());
            Assert.Equal("***", provider.GetProperty("headers").GetProperty("Authorization").GetString());
            Assert.Equal("visible", provider.GetProperty("headers").GetProperty("X-Custom").GetString());

            var humanOut = new StringWriter();
            Assert.Equal(0, ConfigCommand.Run(["dump", "--cwd", cwd], humanOut));
            var human = humanOut.ToString();
            Assert.DoesNotContain("sk-plain-secret", human);
            Assert.DoesNotContain("ghp_secret", human);
            Assert.Contains("\"***\"", human);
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
    public void Schema_OutputsValidJson()
    {
        var sw = new StringWriter();
        var exit = ConfigCommand.Run(["schema"], sw);
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(sw.ToString());
        var props = doc.RootElement.GetProperty("properties");
        Assert.True(props.TryGetProperty("permissions", out _));
        Assert.True(props.TryGetProperty("mcp", out _));
        Assert.True(props.TryGetProperty("codeMode", out _));
        Assert.True(props.TryGetProperty("tool_output", out _));

        var compaction = props.GetProperty("compaction").GetProperty("properties");
        Assert.True(compaction.TryGetProperty("buffer", out _));
        Assert.True(compaction.TryGetProperty("background", out _));
        Assert.True(compaction.TryGetProperty("keep", out _));
        var toolOutput = props.GetProperty("tool_output").GetProperty("properties");
        Assert.True(toolOutput.TryGetProperty("max_lines", out _));
        Assert.True(toolOutput.TryGetProperty("max_bytes", out _));
        var mcpServer = doc.RootElement.GetProperty("$defs").GetProperty("mcpServer").GetProperty("properties");
        Assert.True(mcpServer.TryGetProperty("disabled", out _));
        Assert.True(mcpServer.TryGetProperty("timeout", out _));

        Assert.True(props.TryGetProperty("provider", out _));
        Assert.True(props.TryGetProperty("agent", out _));
        Assert.True(props.TryGetProperty("command", out _));
        var defs = doc.RootElement.GetProperty("$defs");
        Assert.True(defs.GetProperty("provider").GetProperty("properties").TryGetProperty("options", out _));
        Assert.True(defs.GetProperty("model").GetProperty("properties").TryGetProperty("limit", out _));
        Assert.True(defs.GetProperty("agent").GetProperty("properties").TryGetProperty("variant", out _));
        Assert.True(defs.GetProperty("command").GetProperty("properties").TryGetProperty("template", out _));
        Assert.True(defs.GetProperty("skillsConfig").GetProperty("properties").TryGetProperty("paths", out _));
    }

    [Fact]
    public void UnknownOrMissingSubcommand_Returns2WithUsage()
    {
        var sw = new StringWriter();
        Assert.Equal(2, ConfigCommand.Run(["bogus"], sw));
        Assert.Contains("Usage:", sw.ToString());

        var sw2 = new StringWriter();
        Assert.Equal(2, ConfigCommand.Run([], sw2));
        Assert.Contains("Usage:", sw2.ToString());

        var sw3 = new StringWriter();
        Assert.Equal(2, ConfigCommand.Run(["dump", "--nope"], sw3));
    }
}
