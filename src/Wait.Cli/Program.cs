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

var parsed = ArgParser.Parse(args);
var dialect = new OrcaOmpDialect();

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
        PrintHelp(dialect);
        return 0;
}

static async Task<int> RunAcpAsync(ParsedCli parsed, IAcpDialect dialect)
{
    using var trace = new TraceLogger(parsed.TraceFile, parsed.TraceStderr);
    trace.Log(
        "boot",
        $"argv=[{string.Join(", ", parsed.Launch.RawArgs)}] PI_CODING_AGENT_DIR={Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR") ?? "(unset)"}");

    var compat = OmpCompatReader.Load();
    var probeMode = Environment.GetEnvironmentVariable("WAIT_M0_PROBE") == "1";

    await using var transport = new NdjsonTransport(
        Console.OpenStandardInput(),
        Console.OpenStandardOutput(),
        trace);

    JsonRpcPeer peer;
    SessionManager sessions;
    ModelRouter? router = null;

    if (probeMode)
    {
        sessions = new SessionManager(dialect, compat, parsed.Launch, trace);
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
        var processRunner = new Win32JobProcessRunner();
        var fileStore = new Win32AtomicFileStore();
        var imageCodec = new Win32WicImageCodec();
        var searchEngine = new ManagedSearchEngine();
        var shell = ShellResolver.Resolve(config.Shell ?? new ShellConfig());

        var registry = new ToolRegistry();
        BuiltinTools.RegisterAll(registry, config, processRunner, fileStore, imageCodec, searchEngine);

        var skillRoots = new List<string>(config.Skills ?? []);
        skillRoots.AddRange(parsed.Launch.PluginDirs);
        var skills = SkillLoader.Discover(skillRoots);
        var commands = CommandLoader.Discover(config.Commands ?? []);

        router = new ModelRouter();
        var services = new SessionServices
        {
            Dialect = dialect,
            Config = config,
            Catalog = configResult.Catalog,
            Compat = compat,
            Launch = parsed.Launch,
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
            SessionRootOverride = parsed.Launch.SessionDir,
        };

        trace.Log(
            "config",
            $"layers=[{string.Join(", ", configResult.Sources.Select(s => $"{s.Layer}:{s.Path}"))}] models={configResult.Catalog.Models.Count} defaultModel={configResult.Catalog.DefaultModelId ?? "(none)"} warnings={configResult.Warnings.Count}");

        sessions = new SessionManager(services);
        peer = new JsonRpcPeer(transport, trace, sessions.HandleRequestAsync, sessions.HandleNotification);
        sessions.AttachPeer(peer);
    }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    try
    {
        await peer.RunAsync(cts.Token).ConfigureAwait(false);
    }
    finally
    {
        await sessions.DisposeAsync().ConfigureAwait(false);
        router?.Dispose();
    }

    return 0;
}

static void PrintHelp(IAcpDialect dialect)
{
    Console.WriteLine($"WAIT (w8) — headless ACP runtime (dialect version {dialect.AdvertisedVersion})");
    Console.WriteLine("Usage:");
    Console.WriteLine("  w8 acp [--trace-file <path>] [--trace-stderr] [omp-compatible flags...]");
    Console.WriteLine("  w8 config dump [--json] | config schema");
    Console.WriteLine("  w8 doctor");
    Console.WriteLine("  w8 memory [--json]");
    Console.WriteLine("  w8 bench [all|idle|text|images|codemode] [--json] [--quick]");
    Console.WriteLine("  w8 --version");
}
