using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Runtime;
using Wait.Cli.Server;
using Wait.Cli.Session;
using Wait.Cli.Transport;

namespace Wait.Cli.Cli;

/// <summary>
/// Standalone HTTP/SSE control plane and event receiver plane (<c>w8 serve</c>).
/// Loopback-only by default; remote binds require both <c>--allow-remote</c> and <c>--token</c>.
/// </summary>
public static class ServeCommand
{
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct = default)
    {
        var expanded = CliOptionParser.ExpandInlineValues(args);
        var addr = "127.0.0.1:8787";
        string? tokenSpec = null;
        var allowRemote = false;
        string? configPath = null;
        string? cwd = null;
        var untrustedProject = false;
        var ephemeral = false;
        var permissionMode = RuntimePermissionMode.Interactive;
        var idleTimeoutSec = 0;
        string? traceFile = Environment.GetEnvironmentVariable("WAIT_TRACE_FILE");
        var traceStderr = false;

        for (var i = 0; i < expanded.Length; i++)
        {
            var arg = expanded[i];
            if (CliOptionParser.IsHelp(arg))
            {
                PrintUsage(stdout);
                return 0;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--addr", out var addrValue))
            {
                if (string.IsNullOrWhiteSpace(addrValue))
                {
                    stderr.WriteLine("error: --addr requires a value (e.g. 127.0.0.1:8787).");
                    return 2;
                }

                addr = addrValue.Trim();
                continue;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--token", out var tokenValue))
            {
                if (string.IsNullOrWhiteSpace(tokenValue))
                {
                    stderr.WriteLine("error: --token requires a value or env:VAR_NAME.");
                    return 2;
                }

                tokenSpec = tokenValue.Trim();
                continue;
            }

            if (arg == "--allow-remote")
            {
                allowRemote = true;
                continue;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--config", out var cfgValue))
            {
                if (string.IsNullOrWhiteSpace(cfgValue))
                {
                    stderr.WriteLine("error: --config requires a value.");
                    return 2;
                }

                configPath = cfgValue;
                continue;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--cwd", out var cwdValue))
            {
                if (string.IsNullOrWhiteSpace(cwdValue))
                {
                    stderr.WriteLine("error: --cwd requires a value.");
                    return 2;
                }

                cwd = cwdValue;
                continue;
            }

            if (arg == "--untrusted-project")
            {
                untrustedProject = true;
                continue;
            }

            if (arg == "--ephemeral")
            {
                ephemeral = true;
                continue;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--permission-mode", out var permValue))
            {
                if (!TryParsePermissionMode(permValue, out permissionMode))
                {
                    stderr.WriteLine($"error: invalid --permission-mode '{permValue}'. Expected interactive, allow-all, or deny-ask.");
                    return 2;
                }

                continue;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--idle-timeout", out var idleValue))
            {
                if (!int.TryParse(idleValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out idleTimeoutSec) ||
                    idleTimeoutSec < 0)
                {
                    stderr.WriteLine($"error: invalid --idle-timeout '{idleValue}'. Expected non-negative seconds.");
                    return 2;
                }

                continue;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--trace-file", out var tfValue))
            {
                if (string.IsNullOrWhiteSpace(tfValue))
                {
                    stderr.WriteLine("error: --trace-file requires a value.");
                    return 2;
                }

                traceFile = tfValue;
                continue;
            }

            if (arg == "--trace-stderr")
            {
                traceStderr = true;
                continue;
            }

            stderr.WriteLine($"error: unknown option: {arg}");
            PrintUsage(stderr);
            return 2;
        }

        if (!TryParseBindAddress(addr, out var bindIp, out var port, out var parseError))
        {
            stderr.WriteLine($"error: {parseError}");
            return 2;
        }

        string? bearerToken = null;
        if (tokenSpec is not null)
        {
            if (tokenSpec.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
            {
                var envName = tokenSpec["env:".Length..].Trim();
                bearerToken = Environment.GetEnvironmentVariable(envName);
                if (string.IsNullOrEmpty(bearerToken))
                {
                    stderr.WriteLine($"error: environment variable '{envName}' for --token is unset or empty.");
                    return 2;
                }
            }
            else
            {
                bearerToken = tokenSpec;
            }
        }

        if (!IPAddress.IsLoopback(bindIp))
        {
            if (!allowRemote)
            {
                stderr.WriteLine($"error: refusing to bind non-loopback address '{bindIp}' without --allow-remote.");
                return 2;
            }

            if (string.IsNullOrEmpty(bearerToken))
            {
                stderr.WriteLine("error: --allow-remote requires --token <value|env:VAR> for bearer authentication.");
                return 2;
            }
        }

        var effectiveCwd = string.IsNullOrWhiteSpace(cwd)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(cwd);
        if (!Directory.Exists(effectiveCwd))
        {
            stderr.WriteLine($"error: working directory does not exist: {effectiveCwd}");
            return 2;
        }

        using var trace = new TraceLogger(traceFile, traceStderr);
        var dialect = new OrcaAcpDialect();
        using var workspaceFactory = new SessionWorkspaceFactory(
            dialect,
            trace,
            new WorkspaceFactoryOptions(
                OverlayConfigPath: configPath,
                UntrustedProject: untrustedProject,
                DisablePersistedApprovals: ephemeral));

        var initialServices = workspaceFactory.Build(effectiveCwd);
        var shutdownTimeout = TimeSpan.FromMilliseconds(
            initialServices.Config.Runtime?.ShutdownTimeoutMs ?? RuntimeConfig.DefaultShutdownTimeoutMs);

        await using var host = new WaitRuntimeHost(
            workspaceFactory,
            defaultCwd: effectiveCwd,
            permissionMode: permissionMode,
            idleSessionTimeout: idleTimeoutSec > 0 ? TimeSpan.FromSeconds(idleTimeoutSec) : TimeSpan.Zero);

        await using var server = new WaitControlServer(host, bindIp, port, bearerToken, trace);
        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"error: failed to listen on {bindIp}:{port}: {ex.Message}");
            return 1;
        }

        stdout.WriteLine($"listening: {server.BaseUrl}");
        stdout.Flush();

        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            try
            {
                stopCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        };
        Console.CancelKeyPress += cancelHandler;

        PosixSignalRegistration? sigInt = TryRegisterSignal(PosixSignal.SIGINT, () => stopCts.Cancel());
        PosixSignalRegistration? sigTerm = TryRegisterSignal(PosixSignal.SIGTERM, () => stopCts.Cancel());
        try
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stopCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            sigInt?.Dispose();
            sigTerm?.Dispose();
            await server.DisposeAsync().ConfigureAwait(false);
            await host.ShutdownAsync(shutdownTimeout).ConfigureAwait(false);
        }

        return 0;
    }

    internal static bool TryParseBindAddress(string addr, out IPAddress ip, out int port, out string? error)
    {
        ip = IPAddress.Loopback;
        port = 8787;
        error = null;

        if (string.IsNullOrWhiteSpace(addr))
        {
            error = "Bind address cannot be empty.";
            return false;
        }

        string hostPart;
        string portPart;
        if (addr.StartsWith('['))
        {
            var close = addr.IndexOf(']');
            if (close < 0 || close + 2 > addr.Length || addr[close + 1] != ':')
            {
                error = $"Invalid IPv6 bind address '{addr}'. Expected [::1]:8787.";
                return false;
            }

            hostPart = addr[1..close];
            portPart = addr[(close + 2)..];
        }
        else
        {
            var colon = addr.LastIndexOf(':');
            if (colon <= 0 || colon + 1 >= addr.Length)
            {
                error = $"Invalid bind address '{addr}'. Expected host:port (e.g. 127.0.0.1:8787).";
                return false;
            }

            hostPart = addr[..colon];
            portPart = addr[(colon + 1)..];
        }

        if (!int.TryParse(portPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) ||
            port < 0 || port > 65535)
        {
            error = $"Invalid port '{portPart}'. Expected 0..65535.";
            return false;
        }

        if (hostPart.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            ip = IPAddress.Loopback;
            return true;
        }

        if (!IPAddress.TryParse(hostPart, out var parsed))
        {
            error = $"Invalid IP address '{hostPart}'. Use an IP literal or localhost.";
            return false;
        }

        ip = parsed;
        return true;
    }

    private static bool TryParsePermissionMode(string? value, out RuntimePermissionMode mode)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "interactive":
                mode = RuntimePermissionMode.Interactive;
                return true;
            case "allow-all":
                mode = RuntimePermissionMode.AllowAll;
                return true;
            case "deny-ask":
                mode = RuntimePermissionMode.DenyAsk;
                return true;
            default:
                mode = RuntimePermissionMode.Interactive;
                return false;
        }
    }

    private static PosixSignalRegistration? TryRegisterSignal(PosixSignal signal, Action onSignal)
    {
        try
        {
            return PosixSignalRegistration.Create(signal, ctx =>
            {
                ctx.Cancel = true;
                try
                {
                    onSignal();
                }
                catch (ObjectDisposedException)
                {
                }
            });
        }
        catch
        {
            return null;
        }
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("Usage:");
        output.WriteLine("  w8 serve [options]");
        output.WriteLine();
        output.WriteLine("Options:");
        output.WriteLine("  --addr <host:port>            Bind address (default 127.0.0.1:8787; 0 picks ephemeral port)");
        output.WriteLine("  --token <value|env:VAR>       Require Authorization: Bearer <token>");
        output.WriteLine("  --allow-remote                Allow non-loopback bind (requires --token)");
        output.WriteLine("  --config <path>               Overlay config.jsonc path");
        output.WriteLine("  --cwd <dir>                   Default working directory for sessions");
        output.WriteLine("  --untrusted-project           Ignore project-level config/skills/commands/instructions/MCP");
        output.WriteLine("  --ephemeral                   Do not read or write persisted always-allow approvals");
        output.WriteLine("  --permission-mode <mode>      interactive (default) | allow-all | deny-ask");
        output.WriteLine("  --idle-timeout <seconds>      Auto-close idle sessions after N seconds (0 = disabled)");
        output.WriteLine("  --trace-file <path>           Write diagnostic trace to file");
        output.WriteLine("  --trace-stderr                Echo diagnostic trace to stderr");
        output.WriteLine();
        output.WriteLine("Control plane, introspection & event receiver endpoints:");
        output.WriteLine("  GET    /health");
        output.WriteLine("  GET    /v1/models[?cwd=...]");
        output.WriteLine("  GET    /v1/config[?cwd=...]");
        output.WriteLine("  POST   /v1/config/validate");
        output.WriteLine("  POST   /v1/permissions/test");
        output.WriteLine("  GET    /v1/permissions/approvals[?workspace=...]");
        output.WriteLine("  DELETE /v1/permissions/approvals");
        output.WriteLine("  GET    /v1/inspect/{mcp[?connect=true]|skills|commands|tools|prompt}[?cwd=...]");
        output.WriteLine("  GET    /v1/events[?sessionId=...]          (SSE event receiver plane)");
        output.WriteLine("  GET    /v1/sessions");
        output.WriteLine("  POST   /v1/sessions");
        output.WriteLine("  POST   /v1/sessions/{id}/load");
        output.WriteLine("  GET    /v1/sessions/{id}");
        output.WriteLine("  GET    /v1/sessions/{id}/events            (per-session SSE stream)");
        output.WriteLine("  POST   /v1/sessions/{id}/prompt            (JSON or Accept: text/event-stream)");
        output.WriteLine("  POST   /v1/sessions/{id}/cancel");
        output.WriteLine("  POST   /v1/sessions/{id}/mode|model|effort");
        output.WriteLine("  POST   /v1/sessions/{id}/permissions/{requestId}");
        output.WriteLine("  DELETE /v1/sessions/{id}[?closeOnly=true]");
    }
}
