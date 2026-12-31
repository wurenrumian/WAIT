using System.Diagnostics;
using System.Net;
using Wait.Cli.Config;

namespace Wait.Cli.Cli;

public static class DoctorCommand
{
    public static int Run(TextWriter output) => Run(output, configOptions: null);

    public static int Run(TextWriter output, ConfigLoadOptions? configOptions = null)
    {
        var (shellKind, shellPath) = DetectAutoShell();
        var compat = LoadCompat(configOptions);
        var config = ConfigLoader.Load(configOptions);

        var effectiveShell = ResolveEffectiveShell(config.Config.Shell);
        var gatewayProbe = ProbeGateway(config.Catalog);

        output.WriteLine($"os: {Environment.OSVersion}");
        output.WriteLine($"arch: {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
        output.WriteLine($"shell_auto: {shellKind} ({shellPath})");
        output.WriteLine($"shell_effective: {effectiveShell.Kind} ({effectiveShell.Path})");
        output.WriteLine($"omp_compat_dir: {compat.AgentDir ?? "(none)"}");
        output.WriteLine($"omp_compat_models: {compat.Models.Count}");
        output.WriteLine($"omp_compat_default_model: {compat.DefaultModelId ?? "(none)"}");
        output.WriteLine($"omp_compat_mcp_servers: {compat.McpServers.Count}");
        output.WriteLine($"config_files: {(config.Sources.Count == 0 ? "(none)" : string.Join(", ", config.Sources.Select(s => s.Path)))}");
        output.WriteLine($"config_warnings: {config.Warnings.Count}");
        output.WriteLine($"mcp_servers_config: {config.Config.Mcp?.Servers?.Count ?? 0}");
        output.WriteLine($"gateway_probe: {gatewayProbe}");
        return 0;
    }

    public static (string Kind, string Path) DetectAutoShell()
    {
        if (!OperatingSystem.IsWindows())
        {
            return ("sh", "/bin/sh");
        }

        var candidates = new[]
        {
            @"C:\Program Files\Git\bin\bash.exe",
            @"C:\Program Files\Git\usr\bin\bash.exe",
            @"C:\Program Files (x86)\Git\bin\bash.exe",
        };

        foreach (var candidate in candidates)
        {
            if (IsMsysGitBash(candidate))
            {
                return ("git-bash", candidate);
            }
        }

        var comspec = Environment.GetEnvironmentVariable("ComSpec");
        if (string.IsNullOrWhiteSpace(comspec))
        {
            comspec = @"C:\Windows\System32\cmd.exe";
        }

        return ("cmd", comspec);
    }

    private static OmpCompatSnapshot LoadCompat(ConfigLoadOptions? options)
    {
        if (options is null)
        {
            return OmpCompatReader.Load();
        }

        if (!string.IsNullOrWhiteSpace(options.OmpAgentDir))
        {
            return OmpCompatReader.Load(options.OmpAgentDir);
        }

        if (options.Env is not null)
        {
            var envDir = GetEnv(options.Env, "PI_CODING_AGENT_DIR");
            if (!string.IsNullOrWhiteSpace(envDir))
            {
                return OmpCompatReader.Load(envDir);
            }

            var home = GetEnv(options.Env, "HOME");
            if (string.IsNullOrWhiteSpace(home))
            {
                home = GetEnv(options.Env, "USERPROFILE");
            }

            var baseDir = string.IsNullOrWhiteSpace(home) ? Path.GetTempPath() : home!;
            return OmpCompatReader.Load(Path.Combine(baseDir, ".wait-no-omp-compat"));
        }

        return OmpCompatReader.Load();
    }

    private static string? GetEnv(IReadOnlyDictionary<string, string> env, string name)
    {
        if (env.TryGetValue(name, out var exact))
        {
            return exact;
        }

        foreach (var (key, value) in env)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    private static (string Kind, string Path) ResolveEffectiveShell(ShellConfig? shell)
    {
        var kind = string.IsNullOrWhiteSpace(shell?.Kind) ? "auto" : shell!.Kind!.Trim();

        if (kind.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(shell?.Path))
            {
                return ("custom", shell!.Path!);
            }

            return DetectAutoShell();
        }

        if (!string.IsNullOrWhiteSpace(shell?.Path))
        {
            return (kind, shell!.Path!);
        }

        switch (kind.ToLowerInvariant())
        {
            case "cmd":
            {
                var comspec = Environment.GetEnvironmentVariable("ComSpec");
                if (string.IsNullOrWhiteSpace(comspec))
                {
                    comspec = @"C:\Windows\System32\cmd.exe";
                }

                return ("cmd", comspec);
            }

            case "powershell":
                return ("powershell", "powershell.exe");
            case "pwsh":
                return ("pwsh", "pwsh");
            case "git-bash":
            {
                var auto = DetectAutoShell();
                return auto.Kind == "git-bash"
                    ? auto
                    : ("git-bash", @"C:\Program Files\Git\bin\bash.exe");
            }

            default:
                // Explicit path or unknown shell name is passed through verbatim.
                return (kind, kind);
        }
    }

    private static string ProbeGateway(ModelCatalog catalog)
    {
        foreach (var provider in catalog.Providers.Values)
        {
            var baseUrl = provider.BaseUrl;
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                continue;
            }

            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            if (!uri.IsLoopback &&
                !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var probeUrl = baseUrl.TrimEnd('/') + "/models";
            try
            {
                using var handler = new SocketsHttpHandler
                {
                    ConnectTimeout = TimeSpan.FromMilliseconds(800),
                };
                using var client = new HttpClient(handler)
                {
                    Timeout = Timeout.InfiniteTimeSpan,
                };
                using var cts = new CancellationTokenSource(1000);
                using var request = new HttpRequestMessage(HttpMethod.Get, probeUrl);
                using var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                return $"reachable ({probeUrl})";
            }
            catch (OperationCanceledException)
            {
                return $"unreachable ({probeUrl}: timeout)";
            }
            catch (Exception ex)
            {
                var reason = ex.InnerException?.Message ?? ex.Message;
                reason = reason.Replace('\r', ' ').Replace('\n', ' ').Trim();
                return $"unreachable ({probeUrl}: {reason})";
            }
        }

        return "skipped (no local provider)";
    }

    private static bool IsMsysGitBash(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        // Explicitly exclude WSL launcher under System32.
        if (path.Contains(@"\System32\bash.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Process? proc = null;
        try
        {
            proc = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (proc is null)
            {
                return false;
            }

            var readTask = proc.StandardOutput.ReadLineAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            string firstLine;
            try
            {
                firstLine = readTask.WaitAsync(timeout.Token).GetAwaiter().GetResult() ?? string.Empty;
            }
            catch (OperationCanceledException)
            {
                _ = readTask.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Process may have exited concurrently.
                }

                return false;
            }

            return firstLine.Contains("msys", StringComparison.OrdinalIgnoreCase) ||
                   firstLine.Contains("cygwin", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.WaitForExit(200);
                    }
                }
                catch
                {
                }

                proc.Dispose();
            }
        }
    }
}
