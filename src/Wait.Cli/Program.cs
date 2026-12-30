using Wait.Cli.Cli;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Session;
using Wait.Cli.Transport;

var parsed = ArgParser.Parse(args);
var dialect = new OrcaOmpDialect();

switch (parsed.Kind)
{
    case CliCommandKind.Version:
        Console.WriteLine(dialect.AdvertisedVersion);
        return 0;

    case CliCommandKind.Memory:
        return MemoryCommand.Run(Console.Out);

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
    var sessions = new SessionManager(dialect, compat, parsed.Launch, trace);

    await using var transport = new NdjsonTransport(
        Console.OpenStandardInput(),
        Console.OpenStandardOutput(),
        trace);

    var peer = new JsonRpcPeer(
        transport,
        trace,
        sessions.HandleRequestAsync,
        sessions.HandleNotification);
    sessions.AttachPeer(peer);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    await peer.RunAsync(cts.Token).ConfigureAwait(false);
    return 0;
}

static void PrintHelp(IAcpDialect dialect)
{
    Console.WriteLine($"WAIT (w8) — headless ACP runtime (dialect version {dialect.AdvertisedVersion})");
    Console.WriteLine("Usage:");
    Console.WriteLine("  w8 acp [--trace-file <path>] [--trace-stderr] [omp-compatible flags...]");
    Console.WriteLine("  w8 doctor");
    Console.WriteLine("  w8 memory");
    Console.WriteLine("  w8 --version");
}
