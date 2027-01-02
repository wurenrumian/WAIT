using System.Diagnostics;
using System.Runtime.InteropServices;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Platform;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;
using Wait.Cli.Transport;

namespace Wait.Cli.Cli;

/// <summary>ACP stdio host: config/services wiring, transport lifecycle and graceful shutdown.</summary>
public static class AcpHost
{
    public static async Task<int> RunAsync(ParsedCli parsed, IAcpDialect dialect, TextWriter error)
    {
        try
        {
            return await RunAcpCoreAsync(parsed, dialect, error).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Startup failures (trace file, config load, shell resolution, signal registration)
            // must surface a clear diagnostic on stderr instead of a stack trace / silent exit 0.
            WriteStartupFailure(ex, error);
            return 1;
        }
    }

    private static async Task<int> RunAcpCoreAsync(ParsedCli parsed, IAcpDialect dialect, TextWriter error)
    {
        using var trace = new TraceLogger(parsed.TraceFile, parsed.TraceStderr);
        trace.Log(
            "boot",
            $"argv=[{string.Join(", ", parsed.Launch.RawArgs)}] PI_CODING_AGENT_DIR={Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR") ?? "(unset)"}");

        JsonRpcPeer? peer = null;
        IAcpSessionDispatcher? sessions = null;
        ModelRouter? router = null;
        NdjsonTransport? transport = null;
        var sessionsShutdown = false;
        SessionPruneOptions? pruneOptions = null;
        Task? pruneTask = null;
        var shutdownTimeout = TimeSpan.FromMilliseconds(RuntimeConfig.DefaultShutdownTimeoutMs);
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
                    sessions = new ProbeSessionManager(dialect, compat, trace);
                    peer = new JsonRpcPeer(transport, trace, sessions.HandleRequestAsync, sessions.HandleNotification);
                    sessions.AttachPeer(peer);
                }
                else
                {
                    var startCwd = Directory.GetCurrentDirectory();
                    var processRunner = PlatformServices.CreateProcessRunner();
                    var fileStore = PlatformServices.CreateAtomicFileStore();
                    var imageCodec = PlatformServices.CreateImageCodec();
                    var searchEngine = PlatformServices.CreateSearchEngine();
                    var sharedRouter = new ModelRouter();
                    router = sharedRouter;

                    SessionServices BuildWorkspaceServices(string cwd)
                    {
                        var configResult = ConfigLoader.Load(new ConfigLoadOptions(
                            Cwd: cwd,
                            OverlayPath: parsed.ConfigPath,
                            UntrustedProject: parsed.UntrustedProject));
                        foreach (var warning in configResult.Warnings)
                        {
                            trace.Log("config", warning);
                        }

                        var config = configResult.Config;
                        var registry = new ToolRegistry();
                        BuiltinTools.RegisterAll(
                            registry,
                            config,
                            processRunner,
                            fileStore,
                            imageCodec,
                            searchEngine,
                            SessionStore.ResolveRoot(null));

                        trace.Log(
                            "config",
                            $"cwd={cwd} layers=[{string.Join(", ", configResult.Sources.Select(s => $"{s.Layer}:{s.Path}"))}] models={configResult.Catalog.Models.Count} defaultModel={configResult.Catalog.DefaultModelId ?? "(none)"} warnings={configResult.Warnings.Count}");

                        return new SessionServices
                        {
                            Dialect = dialect,
                            Config = config,
                            Catalog = configResult.Catalog,
                            Compat = compat,
                            Trace = trace,
                            Router = sharedRouter,
                            BuiltinTools = registry,
                            ProcessRunner = processRunner,
                            ImageCodec = imageCodec,
                            FileStore = fileStore,
                            Permissions = configResult.Permissions,
                            Shell = ShellResolver.Resolve(config.Shell ?? new ShellConfig()),
                            Skills = SkillLoader.DiscoverFromConfig(config, cwd),
                            Commands = CommandLoader.DiscoverFromConfig(config, cwd),
                            UntrustedProject = parsed.UntrustedProject,
                        };
                    }

                    var services = BuildWorkspaceServices(startCwd);
                    var config = services.Config;
                    shutdownTimeout = TimeSpan.FromMilliseconds(config.Runtime?.ShutdownTimeoutMs ?? RuntimeConfig.DefaultShutdownTimeoutMs);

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

                    sessions = new SessionManager(services, BuildWorkspaceServices);
                    peer = new JsonRpcPeer(transport, trace, sessions.HandleRequestAsync, sessions.HandleNotification);
                    sessions.AttachPeer(peer);
                }
            }
            catch (Exception ex)
            {
                trace.Log("error", $"ACP startup failed: {ex}");
                WriteStartupFailure(ex, error);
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
                    await activeSessions.ShutdownAsync(shutdownTimeout, exitReason, exitKind).ConfigureAwait(false);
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
                    await sessions.ShutdownAsync(shutdownTimeout, "startup_error", "fatal").ConfigureAwait(false);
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

    private static void WriteStartupFailure(Exception ex, TextWriter error)
    {
        try
        {
            error.WriteLine($"w8 acp failed: {ex.GetType().Name}: {ex.Message}");
        }
        catch (IOException)
        {
        }
    }
}
