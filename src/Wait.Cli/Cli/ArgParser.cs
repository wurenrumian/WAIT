using Wait.Cli.Session;

namespace Wait.Cli.Cli;

public enum CliCommandKind
{
    Help,
    Version,
    Acp,
    Memory,
    Doctor,
}

public sealed record ParsedCli(
    CliCommandKind Kind,
    SessionLaunchContext Launch,
    string? TraceFile,
    bool TraceStderr,
    bool MemoryJson = false);

public static class ArgParser
{
    public static ParsedCli Parse(string[] args)
    {
        var pluginDirs = new List<string>();
        string? sessionDir = null;
        string? appendSystemPrompt = null;
        string? model = null;
        string? traceFile = Environment.GetEnvironmentVariable("WAIT_TRACE_FILE");
        var traceStderr = false;
        var memoryJson = false;

        if (args.Length == 0)
        {
            return new ParsedCli(
                CliCommandKind.Help,
                new SessionLaunchContext(args, pluginDirs, sessionDir, appendSystemPrompt, model),
                traceFile,
                traceStderr,
                memoryJson);
        }

        var kind = CliCommandKind.Help;
        var startIndex = 0;

        switch (args[0])
        {
            case "--version":
            case "-v":
            case "version":
                kind = CliCommandKind.Version;
                startIndex = 1;
                break;
            case "acp":
                kind = CliCommandKind.Acp;
                startIndex = 1;
                break;
            case "memory":
                kind = CliCommandKind.Memory;
                startIndex = 1;
                break;
            case "doctor":
                kind = CliCommandKind.Doctor;
                startIndex = 1;
                break;
            case "--help":
            case "-h":
            case "help":
                kind = CliCommandKind.Help;
                startIndex = 1;
                break;
        }

        for (var i = startIndex; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--version" || arg == "-v")
            {
                kind = CliCommandKind.Version;
                continue;
            }

            if (TryConsumeOption(args, ref i, "--plugin-dir", out var pluginDir))
            {
                pluginDirs.Add(pluginDir);
                continue;
            }

            if (TryConsumeOption(args, ref i, "--session-dir", out var sDir))
            {
                sessionDir = sDir;
                continue;
            }

            if (TryConsumeOption(args, ref i, "--append-system-prompt", out var promptFile))
            {
                appendSystemPrompt = promptFile;
                continue;
            }

            if (TryConsumeOption(args, ref i, "--model", out var m))
            {
                model = m;
                continue;
            }

            if (TryConsumeOption(args, ref i, "--trace-file", out var tf))
            {
                traceFile = tf;
                continue;
            }

            if (arg == "--trace-stderr")
            {
                traceStderr = true;
                continue;
            }

            if (arg == "--json" && kind == CliCommandKind.Memory)
            {
                memoryJson = true;
                continue;
            }

            // Unknown flags (e.g. --no-update-check from Orca) are intentionally ignored.
        }

        return new ParsedCli(
            kind,
            new SessionLaunchContext(args, pluginDirs, sessionDir, appendSystemPrompt, model),
            traceFile,
            traceStderr,
            memoryJson);
    }

    private static bool TryConsumeOption(string[] args, ref int index, string optionName, out string value)
    {
        var current = args[index];
        if (current.Equals(optionName, StringComparison.Ordinal))
        {
            if (index + 1 < args.Length)
            {
                index++;
                value = args[index];
                return true;
            }

            value = string.Empty;
            return false;
        }

        var prefix = optionName + "=";
        if (current.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = current[prefix.Length..];
            return true;
        }

        value = string.Empty;
        return false;
    }
}
