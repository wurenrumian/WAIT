using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Wait.Cli.Cli;
using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Cli;

public sealed class MemoryCommandTests
{
    [Fact]
    public void MemoryJson_IsValidWithAllFields()
    {
        var sw = new StringWriter();
        var exit = MemoryCommand.Run(sw, json: true);
        Assert.Equal(0, exit);

        using var doc = JsonDocument.Parse(sw.ToString());
        var root = doc.RootElement;
        foreach (var field in new[]
                 {
                     "pid", "working_set_mb", "private_bytes_mb", "managed_heap_mb", "gc_committed_mb",
                     "gc_gen0", "gc_gen1", "gc_gen2",
                 })
        {
            Assert.True(root.TryGetProperty(field, out _), $"missing field {field}");
        }

        Assert.Equal(Environment.ProcessId, root.GetProperty("pid").GetInt32());
        Assert.False(root.TryGetProperty("jint_heap_mb", out _));
        Assert.True(root.GetProperty("working_set_mb").GetDouble() > 0);
        Assert.True(root.GetProperty("gc_gen0").GetInt32() >= 0);
    }

    [Fact]
    public void MemoryText_KeepsExistingFields()
    {
        var sw = new StringWriter();
        var exit = MemoryCommand.Run(sw);
        Assert.Equal(0, exit);
        var text = sw.ToString();
        Assert.Contains("pid: ", text);
        Assert.Contains("working_set_mb: ", text);
        Assert.Contains("private_bytes_mb: ", text);
        Assert.Contains("managed_heap_mb: ", text);
        Assert.Contains("gc_committed_mb: ", text);
        Assert.Contains("gc_gen0_1_2: ", text);
    }
}

[Collection("TimingSensitive")]
public sealed class DoctorCommandTests
{
    private sealed class TempEnv : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "wait-doctor-tests-" + Guid.NewGuid().ToString("N"));
        public string Home => Path.Combine(Root, "home");
        public string Cwd => Path.Combine(Root, "proj");
        public string OmpDir => Path.Combine(Root, "omp");

        public TempEnv()
        {
            Directory.CreateDirectory(Home);
            Directory.CreateDirectory(Path.Combine(Cwd, ".wait"));
            Directory.CreateDirectory(OmpDir);
        }

        public ConfigLoadOptions Options() => new(
            Cwd: Cwd,
            OmpAgentDir: OmpDir,
            Env: new Dictionary<string, string>
            {
                ["HOME"] = Home,
                ["USERPROFILE"] = Home,
                ["PI_CODING_AGENT_DIR"] = OmpDir,
            });

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static int ReserveClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public void Doctor_OutputsConfigFilesAndGatewayProbe_UnreachableFast()
    {
        using var t = new TempEnv();
        var port = ReserveClosedPort();
        var configPath = Path.Combine(t.Cwd, ".wait", "config.jsonc");
        var shellKind = OperatingSystem.IsWindows() ? "cmd" : "sh";
        File.WriteAllText(configPath, $$"""
            {
              "providers": {
                "local": { "baseUrl": "http://127.0.0.1:{{port}}/v1", "auth": "none" }
              },
              "models": { "local/m": { "provider": "local" } },
              "mcp": { "servers": { "one": { "type": "remote", "url": "http://127.0.0.1:1/mcp" } } },
              "shell": "{{shellKind}}"
            }
            """);

        var sw = new StringWriter();
        var stopwatch = Stopwatch.StartNew();
        var exit = DoctorCommand.Run(sw, t.Options());
        stopwatch.Stop();

        Assert.Equal(0, exit);
        // Generous bound: catches waiting on the default HTTP timeout, tolerates load spikes.
        Assert.True(stopwatch.ElapsedMilliseconds < 5000, $"doctor took {stopwatch.ElapsedMilliseconds}ms");

        var text = sw.ToString();
        Assert.Contains("config_files: ", text);
        Assert.Contains(configPath, text);
        Assert.Contains("config_warnings: 0", text);
        Assert.Contains($"shell_effective: {shellKind} (", text);
        Assert.Contains("mcp_servers_config: 1", text);
        Assert.Contains($"gateway_probe: unreachable (http://127.0.0.1:{port}/v1/models", text);
        // Existing lines preserved.
        Assert.Contains("shell_auto: ", text);
        Assert.Contains("omp_compat_dir: ", text);
    }

    [Fact]
    public void Doctor_ListsConfigWarningText()
    {
        using var t = new TempEnv();
        File.WriteAllText(Path.Combine(t.Cwd, ".wait", "config.jsonc"), """
            { "runtime": { "maxToolStep": 5 }, "shell": "cmd" }
            """);

        var sw = new StringWriter();
        var exit = DoctorCommand.Run(sw, t.Options());

        Assert.Equal(0, exit);
        var text = sw.ToString();
        Assert.Contains("config_warnings: 1", text);
        Assert.Contains("config_warning: unknown key: runtime.maxToolStep", text);
    }

    [Fact]
    public void Doctor_NoLocalProvider_ProbeSkipped()
    {
        using var t = new TempEnv();
        var sw = new StringWriter();
        var exit = DoctorCommand.Run(sw, t.Options());
        Assert.Equal(0, exit);
        var text = sw.ToString();
        Assert.Contains("config_files: (none)", text);
        Assert.Contains("gateway_probe: skipped", text);
    }
}
