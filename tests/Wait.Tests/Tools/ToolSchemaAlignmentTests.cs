using System.Text.Json;
using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class ToolSchemaAlignmentTests
{
    private static JsonElement Schema(ToolHarness h, string name)
    {
        Assert.True(h.Registry.TryGet(name, out var tool));
        using var doc = JsonDocument.Parse(tool.ParametersJsonSchema);
        return doc.RootElement.Clone();
    }

    private static string[] PropertyNames(JsonElement schema) =>
        schema.GetProperty("properties")
            .EnumerateObject()
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

    private static string[] RequiredNames(JsonElement schema) =>
        schema.GetProperty("required")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

    [Fact]
    public void Read_SchemaUsesPathOffsetLimit()
    {
        using var h = new ToolHarness();
        var schema = Schema(h, "read");

        Assert.Equal(new[] { "limit", "offset", "path" }, PropertyNames(schema));
        Assert.Equal(new[] { "path" }, RequiredNames(schema));
        Assert.Equal(2000, schema.GetProperty("properties").GetProperty("limit").GetProperty("default").GetInt32());
    }

    [Fact]
    public void Write_SchemaUsesPathContent()
    {
        using var h = new ToolHarness();
        var schema = Schema(h, "write");

        Assert.Equal(new[] { "content", "path" }, PropertyNames(schema));
        Assert.Equal(new[] { "content", "path" }, RequiredNames(schema));
    }

    [Fact]
    public void Edit_SchemaUsesOpenCodeCamelCaseNamesOnly()
    {
        using var h = new ToolHarness();
        var schema = Schema(h, "edit");

        Assert.Equal(new[] { "newString", "oldString", "path", "replaceAll" }, PropertyNames(schema));
        Assert.Equal(new[] { "newString", "oldString", "path" }, RequiredNames(schema));
        var props = schema.GetProperty("properties");
        Assert.False(props.TryGetProperty("old_string", out _));
        Assert.False(props.TryGetProperty("new_string", out _));
        Assert.False(props.TryGetProperty("replace_all", out _));
        Assert.False(props.GetProperty("replaceAll").GetProperty("default").GetBoolean());
    }

    [Fact]
    public void Glob_SchemaHasHiddenAndLimit()
    {
        using var h = new ToolHarness();
        var schema = Schema(h, "glob");

        Assert.Equal(new[] { "hidden", "limit", "path", "pattern" }, PropertyNames(schema));
        Assert.Equal(new[] { "pattern" }, RequiredNames(schema));
        var props = schema.GetProperty("properties");
        Assert.False(props.GetProperty("hidden").GetProperty("default").GetBoolean());
        Assert.Equal(100, props.GetProperty("limit").GetProperty("default").GetInt32());
    }

    [Fact]
    public void Grep_SchemaUsesOpenCodeNamesWithContextExtension()
    {
        using var h = new ToolHarness();
        var schema = Schema(h, "grep");

        Assert.Equal(
            new[] { "caseSensitive", "context", "include", "limit", "literal", "path", "pattern" },
            PropertyNames(schema));
        Assert.Equal(new[] { "pattern" }, RequiredNames(schema));
        var props = schema.GetProperty("properties");
        Assert.False(props.TryGetProperty("regex", out _));
        Assert.False(props.TryGetProperty("case_sensitive", out _));
        Assert.False(props.GetProperty("literal").GetProperty("default").GetBoolean());
        Assert.True(props.GetProperty("caseSensitive").GetProperty("default").GetBoolean());
        Assert.Equal(100, props.GetProperty("limit").GetProperty("default").GetInt32());
    }

    [Fact]
    public void Shell_SchemaHasWorkdirAndTimeout()
    {
        using var h = new ToolHarness();
        var schema = Schema(h, "shell");

        Assert.Equal(new[] { "command", "timeout", "workdir" }, PropertyNames(schema));
        Assert.Equal(new[] { "command" }, RequiredNames(schema));
        var props = schema.GetProperty("properties");
        Assert.False(props.TryGetProperty("timeout_ms", out _));
        Assert.Equal(120000, props.GetProperty("timeout").GetProperty("default").GetInt32());
    }

    [Fact]
    public void BuiltinTools_PermissionActionsMatchOpenCode()
    {
        using var h = new ToolHarness();
        var expected = new Dictionary<string, string>
        {
            ["read"] = "read",
            ["write"] = "edit",
            ["edit"] = "edit",
            ["glob"] = "glob",
            ["grep"] = "grep",
            ["shell"] = "shell",
        };

        foreach (var (name, action) in expected)
        {
            Assert.True(h.Registry.TryGet(name, out var tool));
            Assert.Equal(action, tool.PermissionAction);
        }
    }

    [Fact]
    public void BuiltinTools_PermissionResourcesUsePatternForGlobAndGrep()
    {
        using var h = new ToolHarness();
        Assert.True(h.Registry.TryGet("glob", out var glob));
        Assert.True(h.Registry.TryGet("grep", out var grep));
        Assert.True(h.Registry.TryGet("edit", out var edit));
        Assert.True(h.Registry.TryGet("shell", out var shell));

        using var globArgs = JsonDocument.Parse("{\"pattern\":\"*.cs\",\"path\":\"src\"}");
        Assert.Equal("*.cs", glob.PermissionResource(globArgs.RootElement, h.Cwd));

        using var grepArgs = JsonDocument.Parse("{\"pattern\":\"needle\",\"path\":\"src\"}");
        Assert.Equal("needle", grep.PermissionResource(grepArgs.RootElement, h.Cwd));

        using var editArgs = JsonDocument.Parse("{\"path\":\"src/a.cs\",\"oldString\":\"a\",\"newString\":\"b\"}");
        Assert.Equal("src/a.cs", edit.PermissionResource(editArgs.RootElement, h.Cwd));

        using var shellArgs = JsonDocument.Parse("{\"command\":\"git status\",\"workdir\":\"src\"}");
        Assert.Equal("git status", shell.PermissionResource(shellArgs.RootElement, h.Cwd));
    }

    [Fact]
    public void Compact_SchemaHasGuidanceParametersWithoutRequiredFields()
    {
        using var h = new ToolHarness();
        var schema = Schema(h, "compact");

        Assert.Equal(new[] { "focus", "forNext", "keep", "notes" }, PropertyNames(schema));
        Assert.False(schema.TryGetProperty("required", out var required) && required.GetArrayLength() > 0);
        Assert.Equal("array", schema.GetProperty("properties").GetProperty("keep").GetProperty("type").GetString());
        Assert.True(h.Registry.TryGet("compact", out var tool));
        Assert.Equal("compact", tool.PermissionAction);
    }

    [Fact]
    public void ToolOutputConfig_DefaultsAlignWithOpenCode()
    {
        var output = new ToolOutputConfig();

        Assert.Equal(2000, output.ReadDefaultLimit);
        Assert.Equal(51200, output.ReadMaxPageBytes);
        Assert.Equal(2000, output.ReadMaxLineChars);
        Assert.Equal(100, output.GlobLimit);
        Assert.Equal(100, output.GrepLimit);

        var schema = ConfigLoader.GenerateSchema();
        Assert.Contains("\"readMaxPageBytes\"", schema);
        Assert.Contains("\"readMaxLineChars\"", schema);
        Assert.Contains("\"globLimit\"", schema);
    }
}
