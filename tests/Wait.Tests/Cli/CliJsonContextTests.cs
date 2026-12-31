using System.Text.Json;
using Wait.Cli.Cli;
using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Cli;

public sealed class CliJsonContextTests
{
    [Fact]
    public void MemoryInfoDto_RoundTripsWithSnakeCaseFieldsAndNoJintField()
    {
        var dto = new MemoryInfoDto
        {
            Pid = 1234,
            WorkingSetMb = 12.5,
            PrivateBytesMb = 20.25,
            ManagedHeapMb = 3.5,
            GcCommittedMb = 8.0,
            GcGen0 = 1,
            GcGen1 = 2,
            GcGen2 = 3,
        };

        var json = JsonSerializer.Serialize(dto, CliJsonContext.Compact.MemoryInfoDto);
        using (var doc = JsonDocument.Parse(json))
        {
            var root = doc.RootElement;
            Assert.Equal(1234, root.GetProperty("pid").GetInt32());
            Assert.Equal(12.5, root.GetProperty("working_set_mb").GetDouble());
            Assert.Equal(20.25, root.GetProperty("private_bytes_mb").GetDouble());
            Assert.Equal(3.5, root.GetProperty("managed_heap_mb").GetDouble());
            Assert.Equal(8.0, root.GetProperty("gc_committed_mb").GetDouble());
            Assert.Equal(1, root.GetProperty("gc_gen0").GetInt32());
            Assert.Equal(2, root.GetProperty("gc_gen1").GetInt32());
            Assert.Equal(3, root.GetProperty("gc_gen2").GetInt32());
            Assert.False(root.TryGetProperty("jint_heap_mb", out _));
        }

        var back = JsonSerializer.Deserialize(json, CliJsonContext.Compact.MemoryInfoDto);
        Assert.NotNull(back);
        Assert.Equal(dto.Pid, back!.Pid);
        Assert.Equal(dto.WorkingSetMb, back.WorkingSetMb);
        Assert.Equal(dto.GcGen2, back.GcGen2);
    }

    [Fact]
    public void ConfigDumpDto_RoundTripsSourcesConfigCatalogAndSessions()
    {
        var dto = new ConfigDumpDto
        {
            Sources = [new ConfigSource("project", "C:/proj/.wait/config.jsonc")],
            Warnings = ["unknown top-level key: bogus"],
            Config = new WaitConfig
            {
                Model = "p/m",
                Shell = new ShellConfig { Kind = "cmd", TimeoutMs = 4321 },
                Sessions = new SessionsConfig
                {
                    RetentionDays = 30,
                    MaxPerDirectory = 5,
                    MaxTotalMB = 50,
                    TrashRetentionDays = 9,
                    PruneOnStart = true,
                },
            },
            Catalog = new CatalogDumpDto
            {
                DefaultModelId = "p/m",
                Models =
                [
                    new ResolvedModel(
                        "p/m",
                        "p",
                        "openai-completions",
                        "Model M",
                        200000,
                        8192,
                        Vision: true,
                        Reasoning: false,
                        ThinkingEfforts: []),
                ],
                Providers =
                [
                    new ResolvedProvider("p", "openai-completions", "http://127.0.0.1:1/v1", "none", null, null, null, null),
                ],
            },
        };

        var json = JsonSerializer.Serialize(dto, CliJsonContext.Compact.ConfigDumpDto);
        using (var doc = JsonDocument.Parse(json))
        {
            var root = doc.RootElement;
            Assert.Equal("project", root.GetProperty("sources")[0].GetProperty("layer").GetString());
            Assert.Equal("p/m", root.GetProperty("catalog").GetProperty("defaultModelId").GetString());
            Assert.Equal("Model M", root.GetProperty("catalog").GetProperty("models")[0].GetProperty("name").GetString());
            var sessions = root.GetProperty("config").GetProperty("sessions");
            Assert.Equal(30, sessions.GetProperty("retentionDays").GetInt32());
            Assert.True(sessions.GetProperty("pruneOnStart").GetBoolean());
        }

        var back = JsonSerializer.Deserialize(json, CliJsonContext.Compact.ConfigDumpDto);
        Assert.NotNull(back);
        Assert.Equal("p/m", back!.Config.Model);
        Assert.Equal("cmd", back.Config.Shell!.Kind);
        Assert.Equal(4321, back.Config.Shell.TimeoutMs);
        Assert.Equal(30, back.Config.Sessions!.RetentionDays);
        Assert.Equal(9, back.Config.Sessions.TrashRetentionDays);
        Assert.True(back.Config.Sessions.PruneOnStart);
        Assert.Equal("p/m", back.Catalog.DefaultModelId);
        Assert.Single(back.Catalog.Models);
        Assert.Single(back.Catalog.Providers);
    }

    [Fact]
    public void WaitJsonContext_SerializesSessionsConfig()
    {
        var config = new WaitConfig
        {
            Sessions = new SessionsConfig { RetentionDays = 12, MaxTotalMB = 34, PruneOnStart = true },
        };

        var json = JsonSerializer.Serialize(config, WaitJsonContext.Compact.WaitConfig);
        using var doc = JsonDocument.Parse(json);
        var sessions = doc.RootElement.GetProperty("sessions");
        Assert.Equal(12, sessions.GetProperty("retentionDays").GetInt32());
        Assert.Equal(34, sessions.GetProperty("maxTotalMB").GetInt64());
        Assert.True(sessions.GetProperty("pruneOnStart").GetBoolean());
    }

    [Fact]
    public void BenchReportDto_SerializesFixedTwoDecimalsNullReasonAndSparseMetrics()
    {
        var dto = new BenchReportDto
        {
            Scenario = "idle",
            Status = "ok",
            Reason = null,
            WorkingSetMb = 12.3,
            PeakWorkingSetMb = 40,
            PrivateMb = 5.556,
            ManagedHeapMb = 1,
            GcCommittedMb = 2,
            DurationMs = 7,
            Metrics = new BenchMetricsDto
            {
                Messages = 10,
                BaselineWorkingSetMb = 3.1,
                Images = [new BenchImageMetricDto { Index = 0, Width = 64, Height = 32, Bytes = 128 }],
            },
            BudgetMb = 40,
            Pass = true,
        };

        var json = JsonSerializer.Serialize(dto, CliJsonContext.Compact.BenchReportDto);
        using (var doc = JsonDocument.Parse(json))
        {
            var root = doc.RootElement;
            Assert.Equal("idle", root.GetProperty("scenario").GetString());
            Assert.True(root.TryGetProperty("reason", out var reason));
            Assert.Equal(JsonValueKind.Null, reason.ValueKind);
            Assert.Equal(12.3, root.GetProperty("workingSetMb").GetDouble());
            Assert.Equal(5.56, root.GetProperty("privateMb").GetDouble());
            Assert.Contains("\"workingSetMb\":12.30", json, StringComparison.Ordinal);
            Assert.Contains("\"peakWorkingSetMb\":40.00", json, StringComparison.Ordinal);
            Assert.Contains("\"privateMb\":5.56", json, StringComparison.Ordinal);

            var metrics = root.GetProperty("metrics");
            Assert.Equal(10, metrics.GetProperty("messages").GetInt64());
            Assert.False(metrics.TryGetProperty("estimatedTokens", out _));
            Assert.False(metrics.TryGetProperty("statements", out _));
            Assert.Contains("\"baselineWorkingSetMb\":3.10", json, StringComparison.Ordinal);
            var image = metrics.GetProperty("images")[0];
            Assert.Equal(0, image.GetProperty("index").GetInt32());
            Assert.Equal(64, image.GetProperty("width").GetInt32());
            Assert.Equal(32, image.GetProperty("height").GetInt32());
            Assert.Equal(128, image.GetProperty("bytes").GetInt32());
        }

        var back = JsonSerializer.Deserialize(json, CliJsonContext.Compact.BenchReportDto);
        Assert.NotNull(back);
        Assert.Equal("idle", back!.Scenario);
        Assert.Null(back.Reason);
        Assert.Equal(12.3, back.WorkingSetMb);
        Assert.Equal(40, back.BudgetMb);
        Assert.True(back.Pass);
    }

    [Fact]
    public void BenchReportDto_FailedShapedRoundTripsEmptyMetrics()
    {
        var dto = new BenchReportDto
        {
            Scenario = "text",
            Status = "failed",
            Reason = "boom",
            Metrics = BenchMetricsDto.Empty,
            BudgetMb = 200,
        };

        var json = JsonSerializer.Serialize(dto, CliJsonContext.Compact.BenchReportDto);
        using (var doc = JsonDocument.Parse(json))
        {
            var root = doc.RootElement;
            Assert.Equal("boom", root.GetProperty("reason").GetString());
            Assert.Equal(JsonValueKind.Object, root.GetProperty("metrics").ValueKind);
            Assert.Empty(root.GetProperty("metrics").EnumerateObject());
            Assert.False(root.GetProperty("pass").GetBoolean());
        }
    }
}
