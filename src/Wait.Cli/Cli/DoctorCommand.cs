using System.Net;
using Wait.Cli.Config;
using Wait.Cli.Platform.Windows;

namespace Wait.Cli.Cli;

public static class DoctorCommand
{
    public static int Run(TextWriter output) => Run(output, configOptions: null);

    public static int Run(TextWriter output, ConfigLoadOptions? configOptions = null)
    {
        var (shellKind, shellPath) = DetectAutoShell();
        var config = ConfigLoader.Load(configOptions);
        var compat = config.Compat;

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
        foreach (var warning in config.Warnings)
        {
            output.WriteLine($"config_warning: {warning}");
        }
        output.WriteLine($"mcp_servers_config: {config.Config.Mcp?.Servers?.Count ?? 0}");
        output.WriteLine($"gateway_probe: {gatewayProbe}");
        return 0;
    }

    public static (string Kind, string Path) DetectAutoShell() => ShellResolver.DetectAutoShell();

    private static (string Kind, string Path) ResolveEffectiveShell(ShellConfig? shell)
    {
        var configured = shell ?? new ShellConfig();
        try
        {
            var plan = ShellResolver.Resolve(configured);
            return (plan.Kind, plan.FileName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or ArgumentException)
        {
            var kind = string.IsNullOrWhiteSpace(configured.Kind) ? "auto" : configured.Kind.Trim();
            return (kind, $"unavailable ({ex.Message})");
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

}
