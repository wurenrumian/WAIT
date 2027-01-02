using System.Text.Json;
using Wait.Cli.Cli;
using Xunit;

namespace Wait.Tests.Cli;

[Collection("TimingSensitive")]
public sealed class BenchCommandTests
{
    private static readonly string[] RequiredFields =
    [
        "scenario",
        "status",
        "reason",
        "workingSetMb",
        "peakWorkingSetMb",
        "privateMb",
        "managedHeapMb",
        "gcCommittedMb",
        "durationMs",
        "metrics",
        "budgetMb",
        "pass",
    ];

    private static (int ExitCode, string Output) Run(params string[] args)
    {
        var writer = new StringWriter();
        var exit = BenchCommand.Run(args, writer);
        return (exit, writer.ToString());
    }

    private static JsonElement ParseSingle(string output)
    {
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        return doc.RootElement.Clone();
    }

    private static void AssertAllFields(JsonElement root)
    {
        foreach (var field in RequiredFields)
        {
            Assert.True(root.TryGetProperty(field, out _), $"missing field {field}");
        }

        Assert.Equal(JsonValueKind.Object, root.GetProperty("metrics").ValueKind);
        Assert.True(root.GetProperty("pass").ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.True(root.GetProperty("workingSetMb").GetDouble() > 0);
        Assert.True(root.GetProperty("peakWorkingSetMb").GetDouble() >= root.GetProperty("workingSetMb").GetDouble());
        var privateMb = root.GetProperty("privateMb").GetDouble();
        Assert.True(OperatingSystem.IsMacOS() ? privateMb >= 0 : privateMb > 0);
        Assert.True(root.GetProperty("managedHeapMb").GetDouble() >= 0);
        Assert.True(root.GetProperty("gcCommittedMb").GetDouble() >= 0);
        Assert.True(root.GetProperty("durationMs").GetInt64() >= 0);
        Assert.True(root.GetProperty("budgetMb").GetInt32() > 0);
    }

    [Fact]
    public void IdleJson_IsValidWithAllFields()
    {
        var (_, output) = Run("idle", "--json");

        var root = ParseSingle(output);
        AssertAllFields(root);
        Assert.Equal("idle", root.GetProperty("scenario").GetString());
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("reason").ValueKind);
        Assert.Equal(40, root.GetProperty("budgetMb").GetInt32());
    }

    [Fact]
    public void TextQuickJson_IsOkWithReasonableMetrics()
    {
        var (_, output) = Run("text", "--quick", "--json");

        var root = ParseSingle(output);
        AssertAllFields(root);
        Assert.Equal("text", root.GetProperty("scenario").GetString());
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("reason").ValueKind);
        Assert.Equal(200, root.GetProperty("budgetMb").GetInt32());

        var metrics = root.GetProperty("metrics");
        Assert.True(metrics.GetProperty("messages").GetInt64() > 0);
        Assert.True(metrics.GetProperty("estimatedTokens").GetInt64() > 0);
        Assert.True(metrics.GetProperty("overflowFiles").GetInt32() > 0);
        Assert.True(metrics.GetProperty("reductions").GetInt32() > 0);
        Assert.True(metrics.GetProperty("estimatedTokens").GetInt64() <= metrics.GetProperty("rawEstimatedTokens").GetInt64());
    }

    [Fact]
    public void ImagesQuickJson_IsOkWithFiveBoundedOutputs()
    {
        var (_, output) = Run("images", "--quick", "--json");

        var root = ParseSingle(output);
        AssertAllFields(root);
        Assert.Equal("images", root.GetProperty("scenario").GetString());
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(120, root.GetProperty("budgetMb").GetInt32());

        var metrics = root.GetProperty("metrics");
        var images = metrics.GetProperty("images");
        Assert.Equal(JsonValueKind.Array, images.ValueKind);
        Assert.Equal(5, images.GetArrayLength());

        long total = 0;
        foreach (var image in images.EnumerateArray())
        {
            var width = image.GetProperty("width").GetInt32();
            var height = image.GetProperty("height").GetInt32();
            var bytes = image.GetProperty("bytes").GetInt32();
            Assert.InRange(width, 1, 1568);
            Assert.InRange(height, 1, 1568);
            Assert.InRange(bytes, 2, 524288);
            total += bytes;
        }

        Assert.Equal(total, metrics.GetProperty("totalOutputBytes").GetInt64());
    }

    [Fact]
    public void CodeModeJson_RunsJintWorkloadWithIncrementBudget()
    {
        var (exit, output) = Run("codemode", "--json");

        Assert.Equal(0, exit);
        var root = ParseSingle(output);
        AssertAllFields(root);
        Assert.Equal("codemode", root.GetProperty("scenario").GetString());
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(30, root.GetProperty("budgetMb").GetInt32());
        Assert.True(root.GetProperty("pass").GetBoolean());
        var metrics = root.GetProperty("metrics");
        Assert.True(metrics.GetProperty("statements").GetInt64() > 1000);
        Assert.True(metrics.GetProperty("codeCalls").GetInt32() > 100);
        Assert.True(metrics.GetProperty("baselineWorkingSetMb").GetDouble() > 0);
    }

    [Fact]
    public void UnknownScenario_Returns2WithUsage()
    {
        var (exit, output) = Run("bogus", "--json");

        Assert.Equal(2, exit);
        Assert.Contains("usage:", output);
        Assert.Contains("idle", output);
    }

    [Fact]
    public void NoArgs_Returns2WithUsage()
    {
        var (exit, output) = Run();

        Assert.Equal(2, exit);
        Assert.Contains("usage:", output);
    }

    [Fact]
    public void UnknownOption_Returns2WithUsage()
    {
        var (exit, output) = Run("idle", "--nope");

        Assert.Equal(2, exit);
        Assert.Contains("usage:", output);
    }

    [Fact]
    public void HumanOutput_IsReadableForCodeMode()
    {
        var (exit, output) = Run("codemode");

        Assert.Equal(0, exit);
        Assert.Contains("scenario: codemode", output);
        Assert.Contains("status: ok", output);
    }
}
