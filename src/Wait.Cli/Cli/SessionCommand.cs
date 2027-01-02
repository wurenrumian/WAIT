using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Session;

namespace Wait.Cli.Cli;

public sealed class SessionListJsonItem
{
    public string Id { get; init; } = "";
    public string? Title { get; init; }
    public string Cwd { get; init; } = "";
    public string CreatedAt { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
    public string? Model { get; init; }
    public int MessageCount { get; init; }
    public long SizeBytes { get; init; }
    public bool Locked { get; init; }
    public ToolCallStats ToolCalls { get; init; } = ToolCallStats.Empty;
}

public sealed class SessionListReportDto
{
    public string Root { get; init; } = "";
    public IReadOnlyList<SessionListJsonItem> Sessions { get; init; } = [];
}

public sealed class SessionCheckIssueDto
{
    public string SessionId { get; init; } = "";
    public string File { get; init; } = "";
    public int? Line { get; init; }
    public string Message { get; init; } = "";
}

public sealed class SessionCheckReportDto
{
    public bool Ok { get; init; }
    public int Sessions { get; init; }
    public IReadOnlyList<SessionCheckIssueDto> Issues { get; init; } = [];
    public IReadOnlyList<string> Fixed { get; init; } = [];
    public IReadOnlyList<string> Repaired { get; init; } = [];
}

public sealed class SessionSearchHitDto
{
    public string Id { get; init; } = "";
    public string? Title { get; init; }
    public string Cwd { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
    public string Snippet { get; init; } = "";
    public int MatchCount { get; init; }
}

public sealed class SessionSearchReportDto
{
    public string Query { get; init; } = "";
    public IReadOnlyList<SessionSearchHitDto> Hits { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed class SessionPruneActionDto
{
    public string Kind { get; init; } = "";
    public string Target { get; init; } = "";
    public string Reason { get; init; } = "";
    public long SizeBytes { get; init; }
    public string Path { get; init; } = "";
}

public sealed class SessionPruneReportDto
{
    public bool DryRun { get; init; }
    public long FreedBytes { get; init; }
    public long TrashedBytes { get; init; }
    public IReadOnlyList<SessionPruneActionDto> Actions { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public static class SessionCommand
{
    private const string IsoFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr) =>
        Run(args, stdout, stderr, stdin: null, interactive: null);

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, TextReader? stdin, bool? interactive)
    {
        if (args.Length == 0)
        {
            PrintUsage(stderr);
            return 2;
        }

        if (args[0] == "--" && args.Length > 1)
        {
            args = args[1..];
        }

        if (HasHelp(args, 0))
        {
            PrintUsage(stdout);
            return 0;
        }

        switch (args[0])
        {
            case "list":
                return RunList(args[1..], stdout, stderr);
            case "show":
                return RunShow(args[1..], stdout, stderr);
            case "export":
                return RunExport(args[1..], stdout, stderr);
            case "rename":
                return RunRename(args[1..], stdout, stderr);
            case "rm":
                return RunRm(args[1..], stdout, stderr, stdin, interactive);
            case "prune":
                return RunPrune(args[1..], stdout, stderr, stdin, interactive);
            case "check":
                return RunCheck(args[1..], stdout, stderr);
            case "search":
                return RunSearch(args[1..], stdout, stderr);
            default:
                stderr.WriteLine($"Unknown session subcommand: {args[0]}");
                PrintUsage(stderr);
                return 2;
        }
    }

    private static bool HasHelp(string[] args, int start)
    {
        // Only leading flags (before the subcommand or "--") count as help. Tokens after the
        // subcommand belong to that subcommand, e.g. `w8 session search -h` is a query.
        for (var i = start; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--" || !arg.StartsWith('-'))
            {
                return false;
            }

            if (arg is "--help" or "-h")
            {
                return true;
            }
        }

        return false;
    }

    // ---------------------------------------------------------------- list

    private static readonly HashSet<string> RootLimitOptions = new(StringComparer.Ordinal) { "--root", "--limit" };

    private static int RunList(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length > 0 && CliOptionParser.IsHelp(args[0]))
        {
            PrintUsage(stdout);
            return 0;
        }

        args = CliOptionParser.ExpandInlineValues(args, RootLimitOptions);
        var json = false;
        string? rootOverride = null;
        string? cwd = null;
        int? limit = null;
        var optionsEnded = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!optionsEnded && CliOptionParser.IsTerminator(arg))
            {
                optionsEnded = true;
                continue;
            }

            if (!optionsEnded && CliOptionParser.TrySplitInline(arg, out var inlineName, out var inlineValue) &&
                inlineName == "--cwd")
            {
                cwd = inlineValue.Length > 0 ? inlineValue : Directory.GetCurrentDirectory();
                continue;
            }

            if (optionsEnded)
            {
                stderr.WriteLine($"Unknown option: {arg}");
                return 2;
            }

            switch (arg)
            {
                case "--json":
                    json = true;
                    break;
                case "--root":
                    if (!TryTakeValue(args, ref i, "--root", stderr, out rootOverride))
                    {
                        return 2;
                    }

                    break;
                case "--cwd":
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        cwd = args[++i];
                    }
                    else
                    {
                        cwd = Directory.GetCurrentDirectory();
                    }

                    break;
                case "--limit":
                    if (!TryTakeValue(args, ref i, "--limit", stderr, out var limitText) ||
                        !TryParseInt(limitText!, 1, "--limit", stderr, out var parsedLimit))
                    {
                        return 2;
                    }

                    limit = parsedLimit;
                    break;
                default:
                    stderr.WriteLine($"Unknown option: {arg}");
                    return 2;
            }
        }

        var root = SessionStore.ResolveRoot(rootOverride);
        var items = SessionAdmin.List(root, cwd, limit);
        if (json)
        {
            var report = new SessionListReportDto
            {
                Root = root,
                Sessions = items.Select(static s => new SessionListJsonItem
                {
                    Id = s.Id,
                    Title = s.Title,
                    Cwd = s.Cwd,
                    CreatedAt = FormatIso(s.CreatedAt),
                    UpdatedAt = FormatIso(s.UpdatedAt),
                    Model = s.Model,
                    MessageCount = s.MessageCount,
                    SizeBytes = s.SizeBytes,
                    Locked = s.Locked,
                    ToolCalls = s.ToolCalls,
                }).ToList(),
            };
            stdout.WriteLine(JsonSerializer.Serialize(report, SessionCliJsonContext.Default.SessionListReportDto));
            return 0;
        }

        stdout.WriteLine("ID\tTITLE\tCWD\tCREATED\tUPDATED\tMODEL\tMSGS\tTOOLS\tBYTES\tLOCKED");
        if (items.Count == 0)
        {
            stdout.WriteLine("(no sessions)");
            return 0;
        }

        foreach (var s in items)
        {
            stdout.WriteLine(string.Join('\t',
                s.Id,
                Sanitize(s.Title ?? "(untitled)", 48),
                Sanitize(s.Cwd, 64),
                FormatIso(s.CreatedAt),
                FormatIso(s.UpdatedAt),
                s.Model ?? "",
                s.MessageCount.ToString(CultureInfo.InvariantCulture),
                s.ToolCalls.Total.ToString(CultureInfo.InvariantCulture),
                s.SizeBytes.ToString(CultureInfo.InvariantCulture),
                s.Locked ? "true" : "false"));
        }

        return 0;
    }

    // ---------------------------------------------------------------- show

    private static int RunShow(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length > 0 && CliOptionParser.IsHelp(args[0]))
        {
            PrintUsage(stdout);
            return 0;
        }

        args = CliOptionParser.ExpandInlineValues(args);
        var json = false;
        var raw = false;
        string? rootOverride = null;
        int? limit = null;
        string? id = null;
        var optionsEnded = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!optionsEnded && CliOptionParser.IsTerminator(arg))
            {
                optionsEnded = true;
                continue;
            }

            if (optionsEnded)
            {
                if (id is not null)
                {
                    stderr.WriteLine($"Unknown option: {arg}");
                    return 2;
                }

                id = arg;
                continue;
            }

            switch (arg)
            {
                case "--json":
                    json = true;
                    break;
                case "--raw":
                    raw = true;
                    break;
                case "--root":
                    if (!TryTakeValue(args, ref i, "--root", stderr, out rootOverride))
                    {
                        return 2;
                    }

                    break;
                case "--limit":
                    if (!TryTakeValue(args, ref i, "--limit", stderr, out var limitText) ||
                        !TryParseInt(limitText!, 1, "--limit", stderr, out var parsedLimit))
                    {
                        return 2;
                    }

                    limit = parsedLimit;
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal) || id is not null)
                    {
                        stderr.WriteLine($"Unknown option: {arg}");
                        return 2;
                    }

                    id = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            stderr.WriteLine("Missing session id. Usage: w8 session show <id> [--json] [--root <dir>] [--limit N] [--raw]");
            return 2;
        }

        var root = SessionStore.ResolveRoot(rootOverride);
        if (raw)
        {
            var rawFile = SessionStore.FindSessionFile(root, id);
            if (rawFile is null)
            {
                stderr.WriteLine($"Session not found: {id}");
                return 1;
            }

            try
            {
                using var stream = new FileStream(rawFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16 * 1024);
                var buffer = ArrayPool<char>.Shared.Rent(16 * 1024);
                try
                {
                    int read;
                    while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        stdout.Write(buffer.AsSpan(0, read));
                    }
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(buffer);
                }

                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                stderr.WriteLine($"Failed to read session file: {ex.Message}");
                return 1;
            }
        }

        var store = SessionStore.Open(root, id);
        if (store is null)
        {
            stderr.WriteLine($"Session not found: {id}");
            return 1;
        }

        using (store)
        {

            if (json)
            {
                var data = SessionAdmin.CreateShowData(root, store, limit);
                stdout.WriteLine(JsonSerializer.Serialize(data, SessionCliJsonContext.Default.SessionShowData));
                return 0;
            }

            DateTimeOffset? updated = null;
            try
            {
                updated = new DateTimeOffset(File.GetLastWriteTimeUtc(store.FilePath), TimeSpan.Zero);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            var locked = SessionLock.IsLocked(root, store.SessionId);
            stdout.Write(SessionAdmin.RenderShow(store, limit, updated, locked));
            return 0;
        }
    }

    // ---------------------------------------------------------------- export

    private static int RunExport(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length > 0 && CliOptionParser.IsHelp(args[0]))
        {
            PrintUsage(stdout);
            return 0;
        }

        args = CliOptionParser.ExpandInlineValues(args);
        string? rootOverride = null;
        string? id = null;
        string? output = null;
        var format = "json";
        var optionsEnded = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!optionsEnded && CliOptionParser.IsTerminator(arg))
            {
                optionsEnded = true;
                continue;
            }

            if (optionsEnded)
            {
                if (id is not null)
                {
                    stderr.WriteLine($"Unknown option: {arg}");
                    return 2;
                }

                id = arg;
                continue;
            }

            switch (arg)
            {
                case "--root":
                    if (!TryTakeValue(args, ref i, "--root", stderr, out rootOverride))
                    {
                        return 2;
                    }

                    break;
                case "--output":
                    if (!TryTakeValue(args, ref i, "--output", stderr, out output))
                    {
                        return 2;
                    }

                    break;
                case "--format":
                    if (!TryTakeValue(args, ref i, "--format", stderr, out var formatText))
                    {
                        return 2;
                    }

                    format = (formatText ?? "").Trim().ToLowerInvariant();
                    if (format is not ("json" or "markdown"))
                    {
                        stderr.WriteLine("Invalid --format value; expected 'json' or 'markdown'.");
                        return 2;
                    }

                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal) || id is not null)
                    {
                        stderr.WriteLine($"Unknown option: {arg}");
                        return 2;
                    }

                    id = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            stderr.WriteLine("Missing session id. Usage: w8 session export <id> [--format json|markdown] [--output <file>] [--root <dir>]");
            return 2;
        }

        var root = SessionStore.ResolveRoot(rootOverride);
        var store = SessionStore.Open(root, id);
        if (store is null)
        {
            stderr.WriteLine($"Session not found: {id}");
            return 1;
        }

        using (store)
        {
            foreach (var warning in store.LoadWarnings)
            {
                stderr.WriteLine($"warning: {warning}");
            }

            if (string.IsNullOrWhiteSpace(output))
            {
                var content = format == "markdown"
                    ? SessionAdmin.RenderMarkdown(store)
                    : JsonSerializer.Serialize(SessionAdmin.CreateExportData(store), SessionCliJsonContext.Default.SessionExportData);
                stdout.Write(content);
                if (content.Length > 0 && content[^1] != '\n')
                {
                    stdout.Write('\n');
                }

                return 0;
            }

            var tempPath = string.Empty;
            try
            {
                var fullOutput = Path.GetFullPath(output!);
                var directory = Path.GetDirectoryName(fullOutput);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // Write to a sibling temp file, then atomically replace the target.
                tempPath = fullOutput + "." + Guid.NewGuid().ToString("N") + ".tmp";
                if (format == "markdown")
                {
                    File.WriteAllText(tempPath, SessionAdmin.RenderMarkdown(store));
                }
                else
                {
                    using var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    JsonSerializer.Serialize(
                        fileStream,
                        SessionAdmin.CreateExportData(store),
                        SessionCliJsonContext.Default.SessionExportData);
                }

                File.Move(tempPath, fullOutput, overwrite: true);
                tempPath = string.Empty;
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                if (tempPath.Length > 0)
                {
                    try
                    {
                        if (File.Exists(tempPath))
                        {
                            File.Delete(tempPath);
                        }
                    }
                    catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                    {
                        // Best-effort temp cleanup; report the original failure.
                    }
                }

                stderr.WriteLine($"Failed to write export file '{output}': {ex.Message}");
                return 1;
            }
        }
    }

    // ---------------------------------------------------------------- rename

    private static int RunRename(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length > 0 && CliOptionParser.IsHelp(args[0]))
        {
            PrintUsage(stdout);
            return 0;
        }

        args = CliOptionParser.ExpandInlineValues(args);
        string? rootOverride = null;
        var positionals = new List<string>();
        var optionsEnded = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!optionsEnded && CliOptionParser.IsTerminator(arg))
            {
                optionsEnded = true;
                continue;
            }

            if (!optionsEnded && arg == "--root")
            {
                if (!TryTakeValue(args, ref i, "--root", stderr, out rootOverride))
                {
                    return 2;
                }
            }
            else if (!optionsEnded && arg.StartsWith("--", StringComparison.Ordinal))
            {
                stderr.WriteLine($"Unknown option: {arg}");
                return 2;
            }
            else
            {
                positionals.Add(arg);
            }
        }

        if (positionals.Count == 0)
        {
            stderr.WriteLine("Missing session id. Usage: w8 session rename <id> <title> [--root <dir>]");
            return 2;
        }

        var id = positionals[0];
        var title = positionals.Count > 1 ? string.Join(' ', positionals.Skip(1)) : string.Empty;
        var root = SessionStore.ResolveRoot(rootOverride);
        var result = SessionAdmin.Rename(root, id, title);
        if (result.Success)
        {
            stdout.WriteLine(result.Message);
        }
        else
        {
            stderr.WriteLine(result.Message);
        }

        return result.ExitCode;
    }

    // ---------------------------------------------------------------- rm

    private static int RunRm(string[] args, TextWriter stdout, TextWriter stderr, TextReader? stdin, bool? interactive)
    {
        if (args.Length > 0 && CliOptionParser.IsHelp(args[0]))
        {
            PrintUsage(stdout);
            return 0;
        }

        args = CliOptionParser.ExpandInlineValues(args);
        string? rootOverride = null;
        string? id = null;
        var purge = false;
        var yes = false;
        var optionsEnded = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!optionsEnded && CliOptionParser.IsTerminator(arg))
            {
                optionsEnded = true;
                continue;
            }

            if (optionsEnded)
            {
                if (id is not null)
                {
                    stderr.WriteLine($"Unknown option: {arg}");
                    return 2;
                }

                id = arg;
                continue;
            }

            switch (arg)
            {
                case "--purge":
                    purge = true;
                    break;
                case "--yes":
                case "-y":
                    yes = true;
                    break;
                case "--root":
                    if (!TryTakeValue(args, ref i, "--root", stderr, out rootOverride))
                    {
                        return 2;
                    }

                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal) || id is not null)
                    {
                        stderr.WriteLine($"Unknown option: {arg}");
                        return 2;
                    }

                    id = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            stderr.WriteLine("Missing session id. Usage: w8 session rm <id> [--purge] [--yes] [--root <dir>]");
            return 2;
        }

        var root = SessionStore.ResolveRoot(rootOverride);
        var isInteractive = interactive ?? (stdin is not null || !Console.IsInputRedirected);
        Func<string, bool>? confirm = null;
        if (!yes && isInteractive)
        {
            var reader = stdin ?? Console.In;
            confirm = prompt =>
            {
                stderr.Write(prompt + " [y/N] ");
                stderr.Flush();
                var line = reader.ReadLine();
                return line is not null
                       && (line.Trim().Equals("y", StringComparison.OrdinalIgnoreCase)
                           || line.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase));
            };
        }

        var result = SessionAdmin.Remove(root, id, purge, yes, confirm);
        if (result.Success)
        {
            stdout.WriteLine(result.Message);
        }
        else
        {
            stderr.WriteLine(result.Message);
        }

        return result.ExitCode;
    }

    // ---------------------------------------------------------------- prune

    private static int RunPrune(string[] args, TextWriter stdout, TextWriter stderr, TextReader? stdin, bool? interactive)
    {
        if (args.Length > 0 && CliOptionParser.IsHelp(args[0]))
        {
            PrintUsage(stdout);
            return 0;
        }

        args = CliOptionParser.ExpandInlineValues(args);
        string? rootOverride = null;
        var dryRun = false;
        var yes = false;
        var json = false;
        int? retentionDays = null;
        int? maxPerDirectory = null;
        long? maxTotalMB = null;
        int? trashRetentionDays = null;
        var optionsEnded = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!optionsEnded && CliOptionParser.IsTerminator(arg))
            {
                optionsEnded = true;
                continue;
            }

            if (optionsEnded)
            {
                stderr.WriteLine($"Unknown option: {arg}");
                return 2;
            }

            switch (arg)
            {
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--yes":
                case "-y":
                    yes = true;
                    break;
                case "--json":
                    json = true;
                    break;
                case "--root":
                    if (!TryTakeValue(args, ref i, "--root", stderr, out rootOverride))
                    {
                        return 2;
                    }

                    break;
                case "--retention-days":
                    if (!TryTakeValue(args, ref i, "--retention-days", stderr, out var retentionText) ||
                        !TryParseInt(retentionText!, 0, "--retention-days", stderr, out var parsedRetention))
                    {
                        return 2;
                    }

                    retentionDays = parsedRetention;
                    break;
                case "--max-per-directory":
                    if (!TryTakeValue(args, ref i, "--max-per-directory", stderr, out var perDirText) ||
                        !TryParseInt(perDirText!, 0, "--max-per-directory", stderr, out var parsedPerDir))
                    {
                        return 2;
                    }

                    maxPerDirectory = parsedPerDir;
                    break;
                case "--max-total-mb":
                    if (!TryTakeValue(args, ref i, "--max-total-mb", stderr, out var totalText) ||
                        !TryParseLong(totalText!, 0, "--max-total-mb", stderr, out var parsedTotal))
                    {
                        return 2;
                    }

                    maxTotalMB = parsedTotal;
                    break;
                case "--trash-retention-days":
                    if (!TryTakeValue(args, ref i, "--trash-retention-days", stderr, out var trashText) ||
                        !TryParseInt(trashText!, 0, "--trash-retention-days", stderr, out var parsedTrash))
                    {
                        return 2;
                    }

                    trashRetentionDays = parsedTrash;
                    break;
                default:
                    stderr.WriteLine($"Unknown option: {args[i]}");
                    return 2;
            }
        }

        var sessionsConfig = new SessionsConfig();
        try
        {
            var loaded = ConfigLoader.Load(new ConfigLoadOptions(Cwd: Directory.GetCurrentDirectory()));
            sessionsConfig = loaded.Config.Sessions ?? new SessionsConfig();
        }
        catch (Exception)
        {
            // Config problems never block explicit prune flags; defaults apply.
        }

        var root = SessionStore.ResolveRoot(rootOverride);
        var isInteractive = interactive ?? (stdin is not null || !Console.IsInputRedirected);
        Func<int, bool>? confirm = null;
        if (!yes && !dryRun && !json && isInteractive)
        {
            var reader = stdin ?? Console.In;
            confirm = count =>
            {
                // Prompts go to stderr so machine-readable stdout stays clean.
                stderr.Write($"Prune {count} item(s)? [y/N] ");
                stderr.Flush();
                var line = reader.ReadLine();
                return line is not null
                       && (line.Trim().Equals("y", StringComparison.OrdinalIgnoreCase)
                           || line.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase));
            };
        }

        var options = new SessionPruneOptions(
            root,
            DryRun: dryRun,
            Yes: yes,
            RetentionDays: retentionDays ?? sessionsConfig.RetentionDays,
            MaxPerDirectory: maxPerDirectory ?? sessionsConfig.MaxPerDirectory,
            MaxTotalMB: maxTotalMB ?? sessionsConfig.MaxTotalMB,
            TrashRetentionDays: trashRetentionDays ?? sessionsConfig.TrashRetentionDays,
            Confirm: confirm);

        var result = SessionAdmin.Prune(options);
        if (result.Error is not null)
        {
            stderr.WriteLine(result.Error);
        }

        if (json)
        {
            if (result.Error is null || result.Actions.Count > 0)
            {
                var report = new SessionPruneReportDto
                {
                    DryRun = result.DryRun,
                    FreedBytes = result.FreedBytes,
                    TrashedBytes = result.TrashedBytes,
                    Actions = result.Actions.Select(static a => new SessionPruneActionDto
                    {
                        Kind = a.Kind,
                        Target = a.Target,
                        Reason = a.Reason,
                        SizeBytes = a.SizeBytes,
                        Path = a.Path,
                    }).ToList(),
                    Warnings = result.Warnings,
                };
                stdout.WriteLine(JsonSerializer.Serialize(report, SessionCliJsonContext.Default.SessionPruneReportDto));
            }
        }
        else
        {
            foreach (var action in result.Actions)
            {
                stdout.WriteLine(result.DryRun
                    ? $"[dry-run] would remove {action.Kind} {action.Target} ({action.Reason}, {action.SizeBytes} bytes)"
                    : $"{(result.Error is null ? "removed" : "planned")} {action.Kind} {action.Target} ({action.Reason}, {action.SizeBytes} bytes)");
            }

            if (result.Error is null)
            {
                if (result.Actions.Count == 0)
                {
                    stdout.WriteLine("Nothing to prune.");
                }
                else if (result.DryRun)
                {
                    stdout.WriteLine($"Dry run: {result.Actions.Count} item(s), {result.FreedBytes} bytes freed, {result.TrashedBytes} bytes moved to trash.");
                }
                else
                {
                    stdout.WriteLine($"Pruned {result.Actions.Count} item(s), freed {result.FreedBytes} bytes, moved {result.TrashedBytes} bytes to trash.");
                }
            }
        }

        foreach (var warning in result.Warnings)
        {
            stderr.WriteLine($"warning: {warning}");
        }

        return result.ExitCode;
    }

    // ---------------------------------------------------------------- check

    private static int RunCheck(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length > 0 && CliOptionParser.IsHelp(args[0]))
        {
            PrintUsage(stdout);
            return 0;
        }

        args = CliOptionParser.ExpandInlineValues(args);
        string? rootOverride = null;
        var fix = false;
        var json = false;
        var optionsEnded = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!optionsEnded && CliOptionParser.IsTerminator(arg))
            {
                optionsEnded = true;
                continue;
            }

            if (optionsEnded)
            {
                stderr.WriteLine($"Unknown option: {arg}");
                return 2;
            }

            switch (arg)
            {
                case "--fix":
                    fix = true;
                    break;
                case "--json":
                    json = true;
                    break;
                case "--root":
                    if (!TryTakeValue(args, ref i, "--root", stderr, out rootOverride))
                    {
                        return 2;
                    }

                    break;
                default:
                    stderr.WriteLine($"Unknown option: {args[i]}");
                    return 2;
            }
        }

        var root = SessionStore.ResolveRoot(rootOverride);
        var result = SessionAdmin.Check(root, fix);
        if (json)
        {
            var report = new SessionCheckReportDto
            {
                Ok = result.Ok,
                Sessions = result.Sessions,
                Issues = result.Issues.Select(static issue => new SessionCheckIssueDto
                {
                    SessionId = issue.SessionId,
                    File = issue.File,
                    Line = issue.Line,
                    Message = issue.Message,
                }).ToList(),
                Fixed = result.Fixed,
                Repaired = result.Repaired,
            };
            stdout.WriteLine(JsonSerializer.Serialize(report, SessionCliJsonContext.Default.SessionCheckReportDto));
        }
        else
        {
            foreach (var issue in result.Issues)
            {
                var line = issue.Line is { } n ? $":{n.ToString(CultureInfo.InvariantCulture)}" : string.Empty;
                stdout.WriteLine($"{issue.File}{line}: {issue.Message}");
            }

            if (fix)
            {
                foreach (var fixedFile in result.Fixed)
                {
                    stdout.WriteLine($"moved to .corrupt: {fixedFile}");
                }
            }

            stdout.WriteLine(result.Ok
                ? $"Checked {result.Sessions} session(s): OK"
                : $"Checked {result.Sessions} session(s): {result.Issues.Count} issue(s) found");
        }

        return result.Ok ? 0 : 1;
    }

    // ---------------------------------------------------------------- search

    private static int RunSearch(string[] args, TextWriter stdout, TextWriter stderr)
    {
        args = CliOptionParser.ExpandInlineValues(args, RootLimitOptions);
        string? rootOverride = null;
        int? limit = null;
        string? cwd = null;
        var json = false;
        var positionals = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                for (var j = i + 1; j < args.Length; j++)
                {
                    positionals.Add(args[j]);
                }

                break;
            }

            // Only treat --help (not short -h, which may be a literal search query) as help.
            if (arg == "--help")
            {
                PrintUsage(stdout);
                return 0;
            }

            switch (arg)
            {
                case "--json":
                    json = true;
                    break;
                case "--root":
                    if (!TryTakeValue(args, ref i, "--root", stderr, out rootOverride))
                    {
                        return 2;
                    }

                    break;
                case "--limit":
                    if (!TryTakeValue(args, ref i, "--limit", stderr, out var limitText) ||
                        !TryParseInt(limitText!, 1, "--limit", stderr, out var parsedLimit))
                    {
                        return 2;
                    }

                    limit = parsedLimit;
                    break;
                case "--cwd":
                    cwd = ParseSearchCwd(args, ref i, positionals);
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                    {
                        stderr.WriteLine($"Unknown option: {arg}");
                        return 2;
                    }

                    positionals.Add(arg);
                    break;
            }
        }

        var query = string.Join(' ', positionals).Trim();
        if (query.Length == 0)
        {
            stderr.WriteLine("Missing search query. Usage: w8 session search <query> [--json] [--root <dir>] [--limit N] [--cwd]");
            return 2;
        }

        var root = SessionStore.ResolveRoot(rootOverride);
        var result = SessionAdmin.Search(root, query, limit, cwd);
        if (json)
        {
            var report = new SessionSearchReportDto
            {
                Query = query,
                Hits = result.Hits.Select(static hit => new SessionSearchHitDto
                {
                    Id = hit.Id,
                    Title = hit.Title,
                    Cwd = hit.Cwd,
                    UpdatedAt = FormatIso(hit.UpdatedAt),
                    Snippet = hit.Snippet,
                    MatchCount = hit.MatchCount,
                }).ToList(),
                Warnings = result.Warnings,
            };
            stdout.WriteLine(JsonSerializer.Serialize(report, SessionCliJsonContext.Default.SessionSearchReportDto));
            return 0;
        }

        foreach (var warning in result.Warnings)
        {
            stderr.WriteLine($"warning: {warning}");
        }

        if (result.Hits.Count == 0)
        {
            stdout.WriteLine("No sessions matched.");
            return 0;
        }

        foreach (var hit in result.Hits)
        {
            stdout.WriteLine($"{hit.Id}\t{FormatIso(hit.UpdatedAt)}\t{hit.Title ?? "(untitled)"}");
            stdout.WriteLine($"  cwd: {hit.Cwd}");
            stdout.WriteLine($"  match ({hit.MatchCount}): {hit.Snippet}");
        }

        return 0;
    }

    // ---------------------------------------------------------------- helpers

    private static string ParseSearchCwd(string[] args, ref int i, List<string> positionals)
    {
        const string Option = "--cwd";
        var arg = args[i];
        if (arg.StartsWith(Option + "=", StringComparison.Ordinal))
        {
            var value = arg[(Option.Length + 1)..];
            return value.Length > 0 ? value : Directory.GetCurrentDirectory();
        }

        if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
        {
            var next = args[i + 1];
            // `--cwd needle` must not swallow the positional query word. Consume the next token
            // as the cwd value only when it looks like a path (or the query is already present).
            if (positionals.Count > 0
                || Path.IsPathRooted(next)
                || next.Contains('/')
                || next.Contains('\\')
                || Directory.Exists(next))
            {
                i++;
                return next;
            }
        }

        return Directory.GetCurrentDirectory();
    }

    private static bool TryTakeValue(string[] args, ref int index, string option, TextWriter stderr, out string? value)
    {
        if (CliOptionParser.TryConsumeValue(args, ref index, option, out value) && value is not null)
        {
            return true;
        }

        stderr.WriteLine($"Option {option} requires a value.");
        value = null;
        return false;
    }

    private static bool TryParseInt(string text, int min, string option, TextWriter stderr, out int value)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) || value < min)
        {
            stderr.WriteLine($"Invalid value for {option}: '{text}' (expected integer >= {min.ToString(CultureInfo.InvariantCulture)}).");
            return false;
        }

        return true;
    }

    private static bool TryParseLong(string text, long min, string option, TextWriter stderr, out long value)
    {
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) || value < min)
        {
            stderr.WriteLine($"Invalid value for {option}: '{text}' (expected integer >= {min.ToString(CultureInfo.InvariantCulture)}).");
            return false;
        }

        return true;
    }

    private static string FormatIso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString(IsoFormat, CultureInfo.InvariantCulture);

    private static string Sanitize(string value, int maxLength)
    {
        var singleLine = value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        return singleLine.Length > maxLength ? singleLine[..maxLength] + "…" : singleLine;
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("WAIT (w8) session management");
        output.WriteLine("Usage:");
        output.WriteLine("  w8 session list [--json] [--root <dir>] [--cwd <path>] [--limit N]");
        output.WriteLine("  w8 session show <id> [--json] [--root <dir>] [--limit N] [--raw]");
        output.WriteLine("  w8 session export <id> [--format json|markdown] [--output <file>] [--root <dir>]");
        output.WriteLine("  w8 session rename <id> <title> [--root <dir>]");
        output.WriteLine("  w8 session rm <id> [--purge] [--yes] [--root <dir>]");
        output.WriteLine("  w8 session prune [--dry-run] [--yes] [--json] [--root <dir>] [--retention-days N] [--max-per-directory N] [--max-total-mb N] [--trash-retention-days N]");
        output.WriteLine("  w8 session check [--fix] [--json] [--root <dir>]");
        output.WriteLine("  w8 session search <query> [--json] [--root <dir>] [--limit N] [--cwd <path>]");
        output.WriteLine("  w8 session --help");
        output.WriteLine("Options:");
        output.WriteLine("  --root <dir>   session root (default: WAIT_SESSION_DIR or ~/.config/wait/sessions)");
        output.WriteLine("  --json         machine-readable JSON output");
    }
}
