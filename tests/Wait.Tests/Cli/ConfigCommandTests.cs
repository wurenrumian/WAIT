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
