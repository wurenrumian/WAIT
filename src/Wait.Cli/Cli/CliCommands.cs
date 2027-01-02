using Wait.Cli.Config;
using Wait.Cli.Dialect;

namespace Wait.Cli.Cli;

/// <summary>One dispatched CLI command: matches root argv and writes results to stdout / errors to stderr.</summary>
public interface ICliCommand
{
    string Name { get; }

    bool Matches(string[] args);

    Task<int> ExecuteAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default);
}

public static class CliHelp
{
    public static void Print(TextWriter output, IAcpDialect dialect)
    {
        output.WriteLine($"WAIT (w8) — pure agent runtime (dialect version {dialect.AdvertisedVersion})");
        output.WriteLine("Usage:");
        output.WriteLine("  w8 acp [--config <path>] [--untrusted-project] [--trace-file <path>] [--trace-stderr]");
        output.WriteLine("  w8 serve [--addr 127.0.0.1:8787] [--token <value|env:VAR>] [--allow-remote] [--permission-mode interactive|allow-all|deny-ask]");
        output.WriteLine("  w8 run [<prompt>] [--format text|json|jsonl] [--session <id>] [--model <id>] [--permission-mode default|allow-all|deny-ask|interactive]");
        output.WriteLine("  w8 config dump [--json] [--config <path>] [--cwd <path>] [--untrusted-project]");
        output.WriteLine("  w8 config schema");
        output.WriteLine("  w8 doctor [--config <path>] [--untrusted-project]");
        output.WriteLine("  w8 memory [--json]");
        output.WriteLine("  w8 bench <all|idle|text|images|codemode> [--json] [--quick]");
        output.WriteLine("  w8 session list|show|export|rename|rm|prune|check|search [options] (w8 session --help)");
        output.WriteLine("  w8 --version");
    }
}

public sealed class ConfigCliCommand : ICliCommand
{
    public string Name => "config";

    public bool Matches(string[] args) => args.Length > 0 && args[0] == "config";

    public Task<int> ExecuteAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default) =>
        Task.FromResult(ConfigCommand.Run(args[1..], stdout, stderr));
}

public sealed class BenchCliCommand : ICliCommand
{
    public string Name => "bench";

    public bool Matches(string[] args) => args.Length > 0 && args[0] == "bench";

    public Task<int> ExecuteAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default) =>
        Task.FromResult(BenchCommand.Run(args[1..], stdout, stderr));
}

public sealed class SessionCliCommand : ICliCommand
{
    public string Name => "session";

    public bool Matches(string[] args) => args.Length > 0 && args[0] == "session";

    public Task<int> ExecuteAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default) =>
        Task.FromResult(SessionCommand.Run(args[1..], stdout, stderr));
}

public sealed class MemoryCliCommand : ICliCommand
{
    public string Name => "memory";

    public bool Matches(string[] args) => args.Length > 0 && args[0] == "memory";

    public Task<int> ExecuteAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        var parsed = ArgParser.Parse(args);
        if (parsed.Error is not null)
        {
            stderr.WriteLine(parsed.Error);
            return Task.FromResult(2);
        }

        if (parsed.ShowHelp)
        {
            CliHelp.Print(stdout, new OrcaAcpDialect());
            return Task.FromResult(0);
        }

        return Task.FromResult(MemoryCommand.Run(stdout, parsed.MemoryJson));
    }
}

public sealed class DoctorCliCommand : ICliCommand
{
    public string Name => "doctor";

    public bool Matches(string[] args) => args.Length > 0 && args[0] == "doctor";

    public Task<int> ExecuteAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        var parsed = ArgParser.Parse(args);
        if (parsed.Error is not null)
        {
            stderr.WriteLine(parsed.Error);
            return Task.FromResult(2);
        }

        if (parsed.ShowHelp)
        {
            CliHelp.Print(stdout, new OrcaAcpDialect());
            return Task.FromResult(0);
        }

        ConfigLoadOptions? options = parsed.ConfigPath is not null || parsed.UntrustedProject
            ? new ConfigLoadOptions(OverlayPath: parsed.ConfigPath, UntrustedProject: parsed.UntrustedProject)
            : null;
        return Task.FromResult(DoctorCommand.Run(stdout, options));
    }
}

public sealed class VersionCliCommand : ICliCommand
{
    public string Name => "version";

    public bool Matches(string[] args) =>
        args.Length > 0 && args[0] is "--version" or "-v" or "version";

    public Task<int> ExecuteAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        var parsed = ArgParser.Parse(args);
        if (parsed.Error is not null)
        {
            stderr.WriteLine(parsed.Error);
            return Task.FromResult(2);
        }

        if (parsed.ShowHelp)
        {
            CliHelp.Print(stdout, new OrcaAcpDialect());
            return Task.FromResult(0);
        }

        stdout.WriteLine(new OrcaAcpDialect().AdvertisedVersion);
        return Task.FromResult(0);
    }
}

public sealed class HelpCliCommand : ICliCommand
{
    public string Name => "help";

    public bool Matches(string[] args) =>
        args.Length == 0 || args[0] is "--help" or "-h" or "help";

    public Task<int> ExecuteAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        var parsed = ArgParser.Parse(args);
        if (parsed.Error is not null)
        {
            stderr.WriteLine(parsed.Error);
            return Task.FromResult(2);
        }

        CliHelp.Print(stdout, new OrcaAcpDialect());
        return Task.FromResult(0);
    }
}

public sealed class ServeCliCommand : ICliCommand
{
    public string Name => "serve";

    public bool Matches(string[] args) => args.Length > 0 && args[0] == "serve";

    public Task<int> ExecuteAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default) =>
        ServeCommand.RunAsync(args[1..], stdout, stderr, ct);
}

public sealed class RunCliCommand : ICliCommand
{
    public string Name => "run";

    public bool Matches(string[] args) => args.Length > 0 && args[0] == "run";

    public Task<int> ExecuteAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default) =>
        RunCommand.RunAsync(args[1..], stdout, stderr, ct);
}

public sealed class AcpCliCommand : ICliCommand
{
    public string Name => "acp";

    public bool Matches(string[] args) => args.Length > 0 && args[0] == "acp";

    public async Task<int> ExecuteAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        var dialect = new OrcaAcpDialect();
        var parsed = ArgParser.Parse(args);
        if (parsed.Error is not null)
        {
            stderr.WriteLine(parsed.Error);
            return 2;
        }

        if (parsed.ShowHelp)
        {
            CliHelp.Print(stdout, dialect);
            return 0;
        }

        return await AcpHost.RunAsync(parsed, dialect, stderr).ConfigureAwait(false);
    }
}

/// <summary>Uniform root command dispatch: subcommands first, then ArgParser-driven root commands.</summary>
public static class CliDispatcher
{
    public static readonly IReadOnlyList<ICliCommand> Commands =
    [
        new ConfigCliCommand(),
        new BenchCliCommand(),
        new SessionCliCommand(),
        new ServeCliCommand(),
        new RunCliCommand(),
        new AcpCliCommand(),
        new MemoryCliCommand(),
        new DoctorCliCommand(),
        new VersionCliCommand(),
        new HelpCliCommand(),
    ];

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct = default)
    {
        foreach (var command in Commands)
        {
            if (command.Matches(args))
            {
                return await command.ExecuteAsync(args, stdout, stderr, ct).ConfigureAwait(false);
            }
        }

        var dialect = new OrcaAcpDialect();
        var parsed = ArgParser.Parse(args);
        if (parsed.Error is not null)
        {
            stderr.WriteLine(parsed.Error);
            if (parsed.Kind == CliCommandKind.Unknown)
            {
                CliHelp.Print(stderr, dialect);
            }

            return 2;
        }

        CliHelp.Print(stdout, dialect);
        return 0;
    }
}
