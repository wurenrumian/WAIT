using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Runtime;
using Wait.Cli.Server;
using Wait.Cli.Session;
using Wait.Cli.Transport;

namespace Wait.Cli.Cli;

/// <summary>
/// Thin headless CLI client (<c>w8 run</c>) built on top of WAIT's HTTP/SSE network contract
/// (<see cref="WaitControlServer"/> + <see cref="WaitControlClient"/>).
/// With <c>--attach &lt;url&gt;</c> (or <c>WAIT_SERVER_URL</c>), it connects directly to a running
/// <c>w8 serve</c> instance; without <c>--attach</c>, it spins up an ephemeral in-process loopback
/// server (<c>127.0.0.1:0</c>) for the lifetime of the run so local and remote execution share the
/// exact same protocol path.
/// </summary>
public static class RunCommand
{
    public static Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct = default) =>
        RunAsync(args, stdout, stderr, stdin: null, interactive: null, workspaceFactoryOverride: null, ct: ct);

    internal static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        TextReader? stdin,
        bool? interactive,
        SessionWorkspaceFactory? workspaceFactoryOverride,
        CancellationToken ct = default)
    {
        var expanded = CliOptionParser.ExpandInlineValues(args);
        string? attachUrl = Environment.GetEnvironmentVariable("WAIT_SERVER_URL");
        string? tokenSpec = Environment.GetEnvironmentVariable("WAIT_SERVER_TOKEN");
        string? cwd = null;
        string? configPath = null;
        string? sessionId = null;
        string? model = null;
        string? effort = null;
        string? mode = null;
        var untrustedProject = false;
        var ephemeral = false;
        var format = "text";
        var permModeText = "default";
        string? traceFile = Environment.GetEnvironmentVariable("WAIT_TRACE_FILE");
        var traceStderr = false;
        var promptParts = new List<string>();
        var optionsEnded = false;

        for (var i = 0; i < expanded.Length; i++)
        {
            var arg = expanded[i];
            if (!optionsEnded && CliOptionParser.IsTerminator(arg))
            {
                optionsEnded = true;
                continue;
            }

            if (optionsEnded)
            {
                promptParts.Add(arg);
                continue;
            }

            if (CliOptionParser.IsHelp(arg))
            {
                PrintUsage(stdout);
                return 0;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--attach", out var attachValue) ||
                CliOptionParser.TryConsumeValue(expanded, ref i, "--server", out attachValue))
            {
                if (string.IsNullOrWhiteSpace(attachValue))
                {
                    stderr.WriteLine("error: --attach requires a server URL (e.g. http://127.0.0.1:8787).");
                    return 2;
                }

                attachUrl = attachValue.Trim();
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

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--cwd", out var cwdValue) ||
                CliOptionParser.TryConsumeValue(expanded, ref i, "--dir", out cwdValue))
            {
                if (string.IsNullOrWhiteSpace(cwdValue))
                {
                    stderr.WriteLine("error: --cwd requires a value.");
                    return 2;
                }

                cwd = cwdValue;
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

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--session", out var sessValue))
            {
                if (string.IsNullOrWhiteSpace(sessValue))
                {
                    stderr.WriteLine("error: --session requires a value.");
                    return 2;
                }

                sessionId = sessValue.Trim();
                continue;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--model", out var modelValue))
            {
                if (string.IsNullOrWhiteSpace(modelValue))
                {
                    stderr.WriteLine("error: --model requires a value.");
                    return 2;
                }

                model = modelValue.Trim();
                continue;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--effort", out var effortValue))
            {
                if (string.IsNullOrWhiteSpace(effortValue))
                {
                    stderr.WriteLine("error: --effort requires a value.");
                    return 2;
                }

                effort = effortValue.Trim();
                continue;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--mode", out var modeValue))
            {
                if (string.IsNullOrWhiteSpace(modeValue))
                {
                    stderr.WriteLine("error: --mode requires a value (full|ask).");
                    return 2;
                }

                mode = modeValue.Trim();
                continue;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--format", out var fmtValue))
            {
                var normalized = fmtValue?.Trim().ToLowerInvariant();
                if (normalized is not ("text" or "json" or "jsonl"))
                {
                    stderr.WriteLine($"error: invalid --format '{fmtValue}'. Expected text, json, or jsonl.");
                    return 2;
                }

                format = normalized;
                continue;
            }

            if (CliOptionParser.TryConsumeValue(expanded, ref i, "--permission-mode", out var pmValue))
            {
                var normalized = pmValue?.Trim().ToLowerInvariant();
                if (normalized is not ("default" or "allow-all" or "deny-ask" or "interactive"))
                {
                    stderr.WriteLine($"error: invalid --permission-mode '{pmValue}'. Expected default, allow-all, deny-ask, or interactive.");
                    return 2;
                }

                permModeText = normalized;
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

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                stderr.WriteLine($"error: unknown option: {arg}");
                PrintUsage(stderr);
                return 2;
            }

            promptParts.Add(arg);
        }

        var isInteractive = interactive ?? (stdin is null && !Console.IsInputRedirected);
        var stdinText = string.Empty;
        if (stdin is not null)
        {
            stdinText = await stdin.ReadToEndAsync(ct).ConfigureAwait(false);
        }
        else if (Console.IsInputRedirected)
        {
            stdinText = await Console.In.ReadToEndAsync(ct).ConfigureAwait(false);
        }

        var cliPrompt = string.Join(' ', promptParts).Trim();
        var prompt = BuildPrompt(cliPrompt, stdinText.Trim());
        if (string.IsNullOrWhiteSpace(prompt))
        {
            stderr.WriteLine("error: missing prompt. Pass a prompt argument or pipe text on stdin.");
            PrintUsage(stderr);
            return 2;
        }

        string? bearerToken = null;
        if (!string.IsNullOrWhiteSpace(tokenSpec))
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

        var isAttached = !string.IsNullOrWhiteSpace(attachUrl);
        if (isAttached)
        {
            var trimmedAttach = attachUrl!.Trim();
            if (!Uri.TryCreate(trimmedAttach, UriKind.Absolute, out var parsedAttach) ||
                (parsedAttach.Scheme != Uri.UriSchemeHttp && parsedAttach.Scheme != Uri.UriSchemeHttps))
            {
                stderr.WriteLine($"error: invalid --attach URL '{attachUrl}': expected an absolute http:// or https:// URL.");
                return 2;
            }

            attachUrl = trimmedAttach;
        }

        string effectiveCwd;
        try
        {
            effectiveCwd = string.IsNullOrWhiteSpace(cwd)
                ? Directory.GetCurrentDirectory()
                : Path.GetFullPath(cwd);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            stderr.WriteLine($"error: invalid working directory '{cwd}': {ex.Message}");
            return 2;
        }

        if (!isAttached && !Directory.Exists(effectiveCwd))
        {
            stderr.WriteLine($"error: working directory does not exist: {effectiveCwd}");
            return 2;
        }

        var resolvedPermMode = permModeText switch
        {
            "allow-all" => RuntimePermissionMode.AllowAll,
            "deny-ask" => RuntimePermissionMode.DenyAsk,
            "interactive" => isInteractive ? RuntimePermissionMode.Interactive : RuntimePermissionMode.DenyAsk,
            _ => isInteractive ? RuntimePermissionMode.Interactive : RuntimePermissionMode.DenyAsk,
        };

        TraceLogger? ownedTrace = null;
        SessionWorkspaceFactory? ownedFactory = null;
        WaitRuntimeHost? ephemeralHost = null;
        WaitControlServer? ephemeralServer = null;

        try
        {
            string targetUrl;
            string? targetToken;
            if (isAttached)
            {
                targetUrl = attachUrl!;
                targetToken = bearerToken;
            }
            else
            {
                SessionWorkspaceFactory factory;
                if (workspaceFactoryOverride is not null)
                {
                    factory = workspaceFactoryOverride;
                }
                else
                {
                    ownedTrace = new TraceLogger(traceFile, traceStderr);
                    ownedFactory = new SessionWorkspaceFactory(
                        dialect: null,
                        ownedTrace,
                        new WorkspaceFactoryOptions(
                            OverlayConfigPath: configPath,
                            UntrustedProject: untrustedProject,
                            DisablePersistedApprovals: ephemeral));
                    factory = ownedFactory;
                }

                // Ephemeral in-process loopback server uses interactive brokerage so permission
                // decisions travel over the exact same HTTP/SSE flow as --attach mode.
                var ephemeralToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                ephemeralHost = new WaitRuntimeHost(
                    factory,
                    defaultCwd: effectiveCwd,
                    permissionMode: RuntimePermissionMode.Interactive);
                ephemeralServer = new WaitControlServer(
                    ephemeralHost,
                    IPAddress.Loopback,
                    port: 0,
                    bearerToken: ephemeralToken,
                    trace: factory.Trace);
                ephemeralServer.Start();

                targetUrl = ephemeralServer.BaseUrl;
                targetToken = ephemeralToken;
            }

            WaitControlClient client;
            try
            {
                client = new WaitControlClient(targetUrl, targetToken);
            }
            catch (Exception ex) when (ex is ArgumentException or UriFormatException or NotSupportedException or InvalidOperationException)
            {
                stderr.WriteLine($"error: invalid server URL '{targetUrl}': {ex.Message}");
                return 2;
            }

            using var ownedClient = client;
            using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            string? activeSessionId = null;
            var openedFreshAttachedSession = false;
            var cancelRequested = 0;

            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                var sid = activeSessionId;
                var isFirstCancel = Interlocked.Increment(ref cancelRequested) == 1;
                if (isFirstCancel && !string.IsNullOrEmpty(sid))
                {
                    // Prefer graceful /cancel so attached servers keep the session open; fall back
                    // to aborting the HTTP stream if the server does not settle within 2 seconds.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await client.CancelTurnAsync(sid, CancellationToken.None).ConfigureAwait(false);
                            await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                        }
                        catch
                        {
                        }

                        try
                        {
                            turnCts.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }, CancellationToken.None);
                    return;
                }

                try
                {
                    turnCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            };
            Console.CancelKeyPress += cancelHandler;

            try
            {
                SessionSnapshotDto snapshot;
                if (!string.IsNullOrEmpty(sessionId))
                {
                    snapshot = await client.LoadSessionAsync(
                        sessionId,
                        new LoadSessionRequestDto { Cwd = cwd is null ? null : effectiveCwd },
                        turnCts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(mode))
                    {
                        snapshot = await client.SetModeAsync(snapshot.SessionId, mode, turnCts.Token).ConfigureAwait(false);
                    }

                    if (!string.IsNullOrEmpty(model))
                    {
                        snapshot = await client.SetModelAsync(snapshot.SessionId, model, turnCts.Token).ConfigureAwait(false);
                    }

                    if (!string.IsNullOrEmpty(effort))
                    {
                        snapshot = await client.SetEffortAsync(snapshot.SessionId, effort, turnCts.Token).ConfigureAwait(false);
                    }
                }
                else
                {
                    snapshot = await client.OpenSessionAsync(
                        new OpenSessionRequestDto
                        {
                            Cwd = effectiveCwd,
                            Model = model,
                            Mode = mode,
                            Effort = effort,
                        },
                        turnCts.Token).ConfigureAwait(false);
                    openedFreshAttachedSession = !string.IsNullOrWhiteSpace(attachUrl);
                }

                activeSessionId = snapshot.SessionId;
                var wroteText = false;

                var response = await client.StreamPromptAsync(
                    snapshot.SessionId,
                    new PromptRequestDto { Prompt = prompt },
                    evt =>
                    {
                        if (format == "jsonl")
                        {
                            stdout.WriteLine(JsonSerializer.Serialize(evt, RuntimeJsonContext.Default.RuntimeEvent));
                            stdout.Flush();
                        }
                        else if (format == "text")
                        {
                            switch (evt.Type)
                            {
                                case "text_delta" when !string.IsNullOrEmpty(evt.Text):
                                    stdout.Write(evt.Text);
                                    stdout.Flush();
                                    wroteText = true;
                                    break;
                                case "tool_call":
                                    stderr.WriteLine($"[tool] {evt.Title ?? evt.Kind ?? evt.ToolCallId}");
                                    stderr.Flush();
                                    break;
                                case "tool_call_update" when evt.Status is "failed":
                                    stderr.WriteLine($"[tool failed] {evt.ToolCallId}: {evt.Text}");
                                    stderr.Flush();
                                    break;
                            }
                        }
                    },
                    async (permEvt, permCt) =>
                    {
                        if (resolvedPermMode == RuntimePermissionMode.AllowAll)
                        {
                            return "allow_once";
                        }

                        if (resolvedPermMode == RuntimePermissionMode.DenyAsk || !isInteractive)
                        {
                            return "reject_once";
                        }

                        var detail = string.IsNullOrWhiteSpace(permEvt.Summary)
                            ? string.Empty
                            : $" ({permEvt.Summary})";
                        stderr.Write($"\n[permission] {permEvt.Title ?? permEvt.Kind ?? permEvt.ToolCallId}{detail} — allow? [y/N/a]: ");
                        stderr.Flush();
                        var answer = (await Console.In.ReadLineAsync(permCt).ConfigureAwait(false))?.Trim().ToLowerInvariant();
                        var decision = answer switch
                        {
                            "y" or "yes" => "allow_once",
                            "a" or "always" => "allow_always",
                            _ => "reject_once",
                        };
                        return decision;
                    },
                    turnCts.Token).ConfigureAwait(false);

                if (format == "text")
                {
                    if (wroteText)
                    {
                        stdout.WriteLine();
                    }
                    else if (!string.IsNullOrEmpty(response.Text))
                    {
                        stdout.WriteLine(response.Text);
                    }
                }
                else if (format == "json")
                {
                    stdout.WriteLine(JsonSerializer.Serialize(response, RuntimeJsonContext.Default.PromptResponseDto));
                }

                return response.StopReason is "end_turn" ? 0 : 3;
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("cancelled.");
                return 3;
            }
            catch (RuntimeControlException ex)
            {
                stderr.WriteLine($"error ({ex.Code}): {ex.Message}");
                return ex.StatusCode is 400 ? 2 : 1;
            }
            catch (HttpRequestException ex)
            {
                stderr.WriteLine($"error (connection_failed): failed to reach WAIT server '{targetUrl}': {ex.Message}");
                return 1;
            }
            catch (Exception ex) when (ex is UriFormatException or NotSupportedException or InvalidOperationException)
            {
                stderr.WriteLine($"error (connection_failed): failed to reach WAIT server '{targetUrl}': {ex.Message}");
                return 1;
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
                if (openedFreshAttachedSession && !string.IsNullOrEmpty(activeSessionId))
                {
                    try
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await client.CloseSessionAsync(activeSessionId, closeCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
            }
        }
        finally
        {
            if (ephemeralServer is not null)
            {
                await ephemeralServer.DisposeAsync().ConfigureAwait(false);
            }

            if (ephemeralHost is not null)
            {
                await ephemeralHost.ShutdownAsync(TimeSpan.FromMilliseconds(RuntimeConfig.DefaultShutdownTimeoutMs)).ConfigureAwait(false);
            }

            ownedFactory?.Dispose();
            ownedTrace?.Dispose();
        }
    }

    private static string BuildPrompt(string cliPrompt, string stdinText)
    {
        if (cliPrompt.Length == 0)
        {
            return stdinText;
        }

        if (stdinText.Length == 0)
        {
            return cliPrompt;
        }

        var sb = new StringBuilder(cliPrompt.Length + stdinText.Length + 2);
        sb.Append(cliPrompt).Append("\n\n").Append(stdinText);
        return sb.ToString();
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("Usage:");
        output.WriteLine("  w8 run [options] <prompt>");
        output.WriteLine("  <stdin> | w8 run [options] [<prompt>]");
        output.WriteLine();
        output.WriteLine("Options:");
        output.WriteLine("  --attach <url>                Attach to a running 'w8 serve' (or WAIT_SERVER_URL)");
        output.WriteLine("  --token <value|env:VAR>       Bearer token for --attach (or WAIT_SERVER_TOKEN)");
        output.WriteLine("  --cwd, --dir <dir>            Working directory (default: current directory)");
        output.WriteLine("  --config <path>               Overlay config.jsonc path (local ephemeral mode)");
        output.WriteLine("  --session <id>                Resume an existing session");
        output.WriteLine("  --model <id[:variant]>        Select model for this run");
        output.WriteLine("  --effort <level>              Select reasoning effort");
        output.WriteLine("  --mode <full|ask>             Execution mode (default: full)");
        output.WriteLine("  --permission-mode <mode>      default | allow-all | deny-ask | interactive");
        output.WriteLine("  --format <text|json|jsonl>    Output receiver format (default: text)");
        output.WriteLine("  --untrusted-project           Ignore project-level config/skills/commands/instructions/MCP");
        output.WriteLine("  --ephemeral                   Do not read or write persisted always-allow approvals");
        output.WriteLine("  --trace-file <path>           Write diagnostic trace to file");
        output.WriteLine("  --trace-stderr                Echo diagnostic trace to stderr");
    }
}
