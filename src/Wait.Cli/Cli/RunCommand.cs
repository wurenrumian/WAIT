using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Runtime;
using Wait.Cli.Session;
using Wait.Cli.Transport;

namespace Wait.Cli.Cli;

/// <summary>
/// Standalone headless CLI execution entry (<c>w8 run</c>) built on the ACP-free
/// <see cref="WaitRuntimeHost"/> control plane and <see cref="RuntimeEventHub"/> receiver plane.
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

        var effectiveCwd = string.IsNullOrWhiteSpace(cwd)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(cwd);
        if (!Directory.Exists(effectiveCwd))
        {
            stderr.WriteLine($"error: working directory does not exist: {effectiveCwd}");
            return 2;
        }

        var resolvedPermMode = permModeText switch
        {
            "allow-all" => RuntimePermissionMode.AllowAll,
            "deny-ask" => RuntimePermissionMode.DenyAsk,
            "interactive" => RuntimePermissionMode.Interactive,
            _ => isInteractive ? RuntimePermissionMode.Interactive : RuntimePermissionMode.DenyAsk,
        };

        Func<PendingPermissionDto, CancellationToken, Task<string>>? interactiveHandler = null;
        if (resolvedPermMode == RuntimePermissionMode.Interactive)
        {
            if (!isInteractive)
            {
                resolvedPermMode = RuntimePermissionMode.DenyAsk;
            }
            else
            {
                interactiveHandler = (req, _) =>
                {
                    stderr.Write($"\n[permission] {req.Title ?? req.Kind ?? req.ToolCallId} — allow? [y/N/a]: ");
                    stderr.Flush();
                    var answer = Console.In.ReadLine()?.Trim().ToLowerInvariant();
                    var decision = answer switch
                    {
                        "y" or "yes" => "allow_once",
                        "a" or "always" => "allow_always",
                        _ => "reject_once",
                    };
                    return Task.FromResult(decision);
                };
            }
        }

        TraceLogger? ownedTrace = null;
        SessionWorkspaceFactory? ownedFactory = null;
        SessionWorkspaceFactory factory;
        if (workspaceFactoryOverride is not null)
        {
            factory = workspaceFactoryOverride;
        }
        else
        {
            ownedTrace = new TraceLogger(traceFile, traceStderr);
            ownedFactory = new SessionWorkspaceFactory(
                new OrcaAcpDialect(),
                ownedTrace,
                new WorkspaceFactoryOptions(
                    OverlayConfigPath: configPath,
                    UntrustedProject: untrustedProject,
                    DisablePersistedApprovals: ephemeral));
            factory = ownedFactory;
        }

        try
        {
            await using var host = new WaitRuntimeHost(
                factory,
                defaultCwd: effectiveCwd,
                permissionMode: resolvedPermMode,
                interactivePermissionHandler: interactiveHandler);

            using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                try
                {
                    turnCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            };
            Console.CancelKeyPress += cancelHandler;

            using var subscription = host.Events.Subscribe();
            var wroteText = false;
            var eventPump = Task.Run(async () =>
            {
                await foreach (var evt in subscription.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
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

                    if (evt.Type is "turn_completed" or "turn_failed")
                    {
                        break;
                    }
                }
            }, CancellationToken.None);

            try
            {
                SessionSnapshotDto snapshot;
                if (!string.IsNullOrEmpty(sessionId))
                {
                    snapshot = await host.LoadSessionAsync(new LoadSessionOptions(sessionId, effectiveCwd), turnCts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(mode))
                    {
                        snapshot = host.SetMode(snapshot.SessionId, mode);
                    }

                    if (!string.IsNullOrEmpty(model))
                    {
                        snapshot = host.SetModel(snapshot.SessionId, model);
                    }

                    if (!string.IsNullOrEmpty(effort))
                    {
                        snapshot = host.SetEffort(snapshot.SessionId, effort);
                    }
                }
                else
                {
                    snapshot = await host.OpenSessionAsync(
                        new OpenSessionOptions(effectiveCwd, model, mode, effort),
                        turnCts.Token).ConfigureAwait(false);
                }

                var response = await host.PromptAsync(snapshot.SessionId, prompt, images: null, turnCts.Token).ConfigureAwait(false);
                await eventPump.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);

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
            catch (RuntimeControlException ex)
            {
                stderr.WriteLine($"error ({ex.Code}): {ex.Message}");
                return ex.StatusCode is 400 ? 2 : 1;
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
                await host.ShutdownAsync(TimeSpan.FromMilliseconds(RuntimeConfig.DefaultShutdownTimeoutMs)).ConfigureAwait(false);
                try
                {
                    await eventPump.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
        finally
        {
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
        output.WriteLine("  --cwd <dir>                   Working directory (default: current directory)");
        output.WriteLine("  --config <path>               Overlay config.jsonc path");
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
