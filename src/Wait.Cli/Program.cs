using System.Diagnostics;
using System.Runtime.InteropServices;
using Wait.Cli.Cli;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Platform.Windows;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;
using Wait.Cli.Transport;

if (args.Length > 0 && args[0] == "config")
{
    return ConfigCommand.Run(args[1..], Console.Out);
}

if (args.Length > 0 && args[0] == "bench")
{
    return BenchCommand.Run(args[1..], Console.Out);
}

if (args.Length > 0 && args[0] == "session")
{
    return SessionCommand.Run(args[1..], Console.Out, Console.Error);
}

var dialect = new OrcaAcpDialect();
var parsed = ArgParser.Parse(args);
if (parsed.Error is not null)
{
    Console.Error.WriteLine(parsed.Error);
    if (parsed.Kind == CliCommandKind.Unknown)
    {
        PrintHelp(Console.Error, dialect);
    }

    return 2;
}

switch (parsed.Kind)
{
    case CliCommandKind.Version:
        Console.WriteLine(dialect.AdvertisedVersion);
        return 0;

    case CliCommandKind.Memory:
        return MemoryCommand.Run(Console.Out, parsed.MemoryJson);

    case CliCommandKind.Doctor:
        return DoctorCommand.Run(Console.Out);

    case CliCommandKind.Acp:
        return await RunAcpAsync(parsed, dialect).ConfigureAwait(false);

    default:
        PrintHelp(Console.Out, dialect);
        return 0;
}

static async Task<int> RunAcpAsync(ParsedCli parsed, IAcpDialect dialect)
{
    try
    {
        return await RunAcpCoreAsync(parsed, dialect).ConfigureAwait(false);
    }
    catch (Exception ex)
    {
        // Startup failures (trace file, config load, shell resolution, signal registration)
        // must surface a clear diagnostic on stderr instead of a stack trace / silent exit 0.
        WriteStartupFailure(ex);
        return 1;
    }
}

static async Task<int> RunAcpCoreAsync(ParsedCli parsed, IAcpDialect dialect)
{
    using var trace = new TraceLogger(parsed.TraceFile, parsed.TraceStderr);
    trace.Log(
        "boot",
        $"argv=[{string.Join(", ", parsed.Launch.RawArgs)}] PI_CODING_AGENT_DIR={Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR") ?? "(unset)"}");

    JsonRpcPeer? peer = null;
    SessionManager? sessions = null;
    ModelRouter? router = null;
    NdjsonTransport? transport = null;
    var sessionsShutdown = false;
    SessionPruneOptions? pruneOptions = null;
    Task? pruneTask = null;
    try
    {
        try
        {
            var compat = OmpCompatReader.Load();
            var probeMode = Environment.GetEnvironmentVariable("WAIT_M0_PROBE") == "1";

            transport = new NdjsonTransport(
                Console.OpenStandardInput(),
                NdjsonTransport.OpenStandardOutput(),
                trace,
                leaveOpen: false);

            if (probeMode)
            {
                sessions = new SessionManager(dialect, compat, trace);
                peer = new JsonRpcPeer(transport, trace, sessions.HandleRequestAsync, sessions.HandleNotification);
                sessions.AttachPeer(peer);
            }
            else
            {
                var configResult = ConfigLoader.Load(new ConfigLoadOptions(Cwd: Directory.GetCurrentDirectory()));
                foreach (var warning in configResult.Warnings)
                {
                    trace.Log("config", warning);
                }

                var config = configResult.Config;

                if (config.Sessions is { PruneOnStart: true } sessionsConfig && SessionAdmin.HasPruneLimits(sessionsConfig))
                {
                    pruneOptions = new SessionPruneOptions(
                        SessionStore.ResolveRoot(null),
                        DryRun: false,
                        Yes: true,
                        RetentionDays: sessionsConfig.RetentionDays,
                        MaxPerDirectory: sessionsConfig.MaxPerDirectory,
                        MaxTotalMB: sessionsConfig.MaxTotalMB,
                        TrashRetentionDays: sessionsConfig.TrashRetentionDays);
                }

                var processRunner = new Win32JobProcessRunner();
                var fileStore = new Win32AtomicFileStore();
                var imageCodec = new Win32WicImageCodec();
                var searchEngine = new ManagedSearchEngine();
                var shell = ShellResolver.Resolve(config.Shell ?? new ShellConfig());

                var registry = new ToolRegistry();
                BuiltinTools.RegisterAll(registry, config, processRunner, fileStore, imageCodec, searchEngine);

                var skills = SkillLoader.DiscoverFromConfig(config);
                var commands = CommandLoader.DiscoverFromConfig(config);

                router = new ModelRouter();
                var services = new SessionServices
                {
                    Dialect = dialect,
                    Config = config,
                    Catalog = configResult.Catalog,
                    Compat = compat,
                    Trace = trace,
                    Router = router,
                    BuiltinTools = registry,
                    ProcessRunner = processRunner,
                    ImageCodec = imageCodec,
                    FileStore = fileStore,
                    Permissions = configResult.Permissions,
                    Shell = shell,
                    Skills = skills,
                    Commands = commands,
                };

                trace.Log(
                    "config",
                    $"layers=[{string.Join(", ", configResult.Sources.Select(s => $"{s.Layer}:{s.Path}"))}] models={configResult.Catalog.Models.Count} defaultModel={configResult.Catalog.DefaultModelId ?? "(none)"} warnings={configResult.Warnings.Count}");

                sessions = new SessionManager(services);
                peer = new JsonRpcPeer(transport, trace, sessions.HandleRequestAsync, sessions.HandleNotification);
                sessions.AttachPeer(peer);
            }
        }
        catch (Exception ex)
        {
            trace.Log("error", $"ACP startup failed: {ex}");
            WriteStartupFailure(ex);
            return 1;
        }

        var activePeer = peer!;
        var activeSessions = sessions!;
        var activeTransport = transport!;

        using var cts = new CancellationTokenSource();
        if (pruneOptions is { } startupPrune)
        {
            var pruneToken = cts.Token;
            pruneTask = Task.Run(
                () =>
                {
                    if (pruneToken.IsCancellationRequested)
                    {
                        return;
                    }

                    try
                    {
                        var pruneResult = SessionAdmin.Prune(startupPrune);
                        trace.Log(
                            "sessions",
                            $"pruneOnStart actions={pruneResult.Actions.Count} freed={pruneResult.FreedBytes} error={pruneResult.Error ?? "(none)"}");
                    }
                    catch (Exception ex)
                    {
                        trace.Log("sessions", $"pruneOnStart failed: {ex.Message}");
                    }
                },
                pruneToken);
        }

        var signalRequested = 0;

        void RequestShutdown()
        {
            Interlocked.Exchange(ref signalRequested, 1);
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            RequestShutdown();
        };
        Console.CancelKeyPress += cancelHandler;

        static PosixSignalRegistration? TryRegisterSignal(PosixSignal signal, Action<PosixSignalContext> handler)
        {
            try
            {
                return PosixSignalRegistration.Create(signal, handler);
            }
            catch (Exception)
            {
                return null;
            }
        }

        using var sigterm = TryRegisterSignal(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            RequestShutdown();
        });
        using var sighup = TryRegisterSignal(PosixSignal.SIGHUP, context =>
        {
            context.Cancel = true;
            RequestShutdown();
        });

        var exitReason = "eof";
        var exitKind = "normal";
        var fatal = false;
        try
        {
            await activePeer.RunAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Ctrl+C / SIGTERM: graceful shutdown below.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or TransportClosedException)
        {
            trace.Log("error", $"ACP transport closed: {ex.Message}");
        }
        catch (Exception ex)
        {
            fatal = true;
            trace.Log("error", $"Fatal ACP runtime error: {ex}");
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            if (!fatal && activePeer.CloseError is not null && !activeTransport.IsFaulted)
            {
                // A malformed/oversized inbound frame is a protocol failure, not a normal EOF.
                fatal = true;
                trace.Log("error", $"ACP stdin protocol error: {activePeer.CloseError.Message}");
            }

            if (fatal)
            {
                exitReason = "fatal";
                exitKind = "fatal";
            }
            else if (Volatile.Read(ref signalRequested) != 0)
            {
                exitReason = "signal";
                exitKind = "signal";
            }
            else if (activeTransport.IsFaulted)
            {
                exitReason = "stdout_closed";
                exitKind = "normal";
            }

            var shutdownWatch = Stopwatch.StartNew();
            try
            {
                await activeSessions.ShutdownAsync(TimeSpan.FromSeconds(3), exitReason, exitKind).ConfigureAwait(false);
                sessionsShutdown = true;
            }
            catch (Exception ex)
            {
                trace.Log("warn", $"graceful shutdown failed: {ex.Message}");
            }

            trace.Log(
                "shutdown",
                $"reason={exitReason} kind={exitKind} elapsedMs={shutdownWatch.ElapsedMilliseconds}");
        }

        return fatal ? 1 : 0;
    }
    finally
    {
        peer?.Dispose();

        if (!sessionsShutdown && sessions is not null)
        {
            try
            {
                await sessions.ShutdownAsync(TimeSpan.FromSeconds(3), "startup_error", "fatal").ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup after a failed startup.
            }
        }

        router?.Dispose();

        if (pruneTask is not null)
        {
            try
            {
                await Task.WhenAny(pruneTask, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
            }
            catch
            {
                // Background prune must never block shutdown.
            }
        }

        if (transport is not null)
        {
            try
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}

static void WriteStartupFailure(Exception ex)
{
    try
    {
        Console.Error.WriteLine($"w8 acp failed: {ex.GetType().Name}: {ex.Message}");
    }
    catch (IOException)
    {
    }
}

static void PrintHelp(TextWriter output, IAcpDialect dialect)
{
    output.WriteLine($"WAIT (w8) — pure agent runtime (dialect version {dialect.AdvertisedVersion})");
    output.WriteLine("Usage:");
    output.WriteLine("  w8 acp [--trace-file <path>] [--trace-stderr]");
    output.WriteLine("  w8 config dump [--json] | config schema");
    output.WriteLine("  w8 doctor");
    output.WriteLine("  w8 memory [--json]");
    output.WriteLine("  w8 bench [all|idle|text|images|codemode] [--json] [--quick]");
    output.WriteLine("  w8 session list|show|export|rename|rm|prune|check|search [options] (w8 session --help)");
    output.WriteLine("  w8 session --help");
    output.WriteLine("  w8 --version");
}
