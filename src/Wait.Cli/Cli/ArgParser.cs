using Wait.Cli.Session;

namespace Wait.Cli.Cli;

public enum CliCommandKind
{
    Help,
    Version,
    Acp,
    Memory,
    Doctor,
    Unknown,
}

public sealed record ParsedCli(
    CliCommandKind Kind,
    SessionLaunchContext Launch,
    string? TraceFile,
    bool TraceStderr,
    bool MemoryJson = false,
    string? Error = null,
    string? ConfigPath = null,
    bool UntrustedProject = false,
    bool ShowHelp = false);

public static class ArgParser
{
    public static ParsedCli Parse(string[] args)
    {
        string? traceFile = Environment.GetEnvironmentVariable("WAIT_TRACE_FILE");
        var traceStderr = false;
        var memoryJson = false;
        string? configPath = null;
        var untrustedProject = false;
        var showHelp = false;

        if (args.Length == 0)
        {
            return new ParsedCli(
                CliCommandKind.Help,
                new SessionLaunchContext(args),
                traceFile,
                traceStderr,
                memoryJson);
        }

        var kind = CliCommandKind.Help;
        var startIndex = 1;
        string? error = null;

        switch (args[0])
        {
            case "--version":
            case "-v":
            case "version":
                kind = CliCommandKind.Version;
                break;
            case "acp":
                kind = CliCommandKind.Acp;
                break;
            case "memory":
                kind = CliCommandKind.Memory;
                break;
            case "doctor":
                kind = CliCommandKind.Doctor;
                break;
            case "--help":
            case "-h":
            case "help":
                kind = CliCommandKind.Help;
                break;
            default:
                kind = CliCommandKind.Unknown;
                error = $"Unknown command: {args[0]}";
                return new ParsedCli(
                    kind,
                    new SessionLaunchContext(args),
                    traceFile,
                    traceStderr,
                    memoryJson,
                    error);
        }

        for (var i = startIndex; i < args.Length; i++)
        {
            var arg = args[i];
            if (CliOptionParser.IsTerminator(arg))
            {
                break;
            }

            if (CliOptionParser.TryConsumeValue(args, ref i, "--trace-file", out var tf))
            {
                if (string.IsNullOrWhiteSpace(tf))
                {
                    return new ParsedCli(
                        kind,
                        new SessionLaunchContext(args),
                        traceFile,
                        traceStderr,
                        memoryJson,
                        "Option --trace-file requires a value.");
                }

                traceFile = tf;
                continue;
            }

            if (arg == "--trace-stderr")
            {
                traceStderr = true;
                continue;
            }

            if (CliOptionParser.TryConsumeValue(args, ref i, "--config", out var cfg))
            {
                if (string.IsNullOrWhiteSpace(cfg))
                {
                    return new ParsedCli(
                        kind,
                        new SessionLaunchContext(args),
                        traceFile,
                        traceStderr,
                        memoryJson,
                        "Option --config requires a value.");
                }

                configPath = cfg;
                continue;
            }

            if (arg == "--json" && kind == CliCommandKind.Memory)
            {
                memoryJson = true;
                continue;
            }

            if (CliOptionParser.IsHelp(arg))
            {
                showHelp = true;
                continue;
            }

            if (arg == "--untrusted-project")
            {
                untrustedProject = true;
                continue;
            }

            // Unknown flags are ignored for forward compatibility with host launchers.
        }

        return new ParsedCli(
            kind,
            new SessionLaunchContext(args),
            traceFile,
            traceStderr,
            memoryJson,
            Error: error,
            ConfigPath: configPath,
            UntrustedProject: untrustedProject,
            ShowHelp: showHelp);
    }
}
