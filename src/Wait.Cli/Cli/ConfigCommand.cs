using System.Text.Json;
using Wait.Cli.Config;

namespace Wait.Cli.Cli;

public static class ConfigCommand
{
    public static int Run(string[] args, TextWriter output) => Run(args, output, output);

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0)
        {
            PrintUsage(stderr);
            return 2;
        }

        if (CliOptionParser.IsHelp(args[0]))
        {
            PrintUsage(stdout);
            return 0;
        }

        switch (args[0])
        {
            case "dump":
                return RunDump(args[1..], stdout, stderr);
            case "schema":
                return RunSchema(args[1..], stdout, stderr);
            default:
                stderr.WriteLine($"error: unknown subcommand: {args[0]}");
                PrintUsage(stderr);
                return 2;
        }
    }

    private static int RunSchema(string[] args, TextWriter stdout, TextWriter stderr)
    {
        foreach (var arg in args)
        {
            if (CliOptionParser.IsHelp(arg))
            {
                PrintUsage(stdout);
                return 0;
            }

            stderr.WriteLine($"error: unknown option: {arg}");
            PrintUsage(stderr);
            return 2;
        }

        stdout.WriteLine(ConfigLoader.GenerateSchema());
        return 0;
    }

    private static int RunDump(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var json = false;
        string? configPath = null;
        string? cwd = null;
        var untrustedProject = false;
        var optionsEnded = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!optionsEnded && CliOptionParser.IsTerminator(arg))
            {
                optionsEnded = true;
                continue;
            }

            if (!optionsEnded && CliOptionParser.IsHelp(arg))
            {
                PrintUsage(stdout);
                return 0;
            }

            if (!optionsEnded && arg == "--json")
            {
                json = true;
                continue;
            }

            if (!optionsEnded && CliOptionParser.TryConsumeValue(args, ref i, "--config", out var configValue))
            {
                if (configValue is null)
                {
                    return MissingValue("--config", stderr);
                }

                configPath = configValue;
                continue;
            }

            if (!optionsEnded && CliOptionParser.TryConsumeValue(args, ref i, "--cwd", out var cwdValue))
            {
                if (cwdValue is null)
                {
                    return MissingValue("--cwd", stderr);
                }

                cwd = cwdValue;
                continue;
            }

            if (!optionsEnded && arg == "--untrusted-project")
            {
                untrustedProject = true;
                continue;
            }

            stderr.WriteLine($"error: unknown option: {arg}");
            PrintUsage(stderr);
            return 2;
        }

        var result = ConfigLoader.Load(new ConfigLoadOptions(
            Cwd: cwd,
            OverlayPath: configPath,
            UntrustedProject: untrustedProject));
        RedactSecrets(result);

        if (json)
        {
            var dto = new ConfigDumpDto
            {
                Sources = result.Sources,
                Warnings = result.Warnings,
                Config = result.Config,
                Catalog = new CatalogDumpDto
                {
                    DefaultModelId = result.Catalog.DefaultModelId,
                    Models = result.Catalog.Models,
                    Providers = result.Catalog.Providers.Values.Select(RedactProvider).ToArray(),
                },
            };
            stdout.WriteLine(JsonSerializer.Serialize(dto, CliJsonContext.Compact.ConfigDumpDto));
            return 0;
        }

        stdout.WriteLine("sources:");
        if (result.Sources.Count == 0)
        {
            stdout.WriteLine("  (none)");
        }
        else
        {
            foreach (var source in result.Sources)
            {
                stdout.WriteLine($"  {source.Layer}: {source.Path}");
            }
        }

        stdout.WriteLine("warnings:");
        if (result.Warnings.Count == 0)
        {
            stdout.WriteLine("  (none)");
        }
        else
        {
            foreach (var warning in result.Warnings)
            {
                stdout.WriteLine($"  - {warning}");
            }
        }

        stdout.WriteLine("config:");
        stdout.WriteLine(JsonSerializer.Serialize(result.Config, WaitJsonContext.Indented.WaitConfig));
        return 0;
    }

    private const string Redacted = "***";

    private static readonly string[] SensitiveNameFragments =
    [
        "auth", "cookie", "token", "secret", "password", "passwd", "credential",
        "apikey", "api-key", "api_key", "accesskey", "access-key", "access_key",
        "privatekey", "private-key", "private_key",
    ];

    /// <summary>
    /// The dump echoes the effective config, which has <c>{env:...}</c> already resolved, so API keys
    /// and credential-bearing headers/environment variables must be masked before printing.
    /// </summary>
    private static void RedactSecrets(ConfigLoadResult result)
    {
        if (result.Config.Providers is { } providers)
        {
            foreach (var provider in providers.Values)
            {
                if (provider is null)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(provider.ApiKey))
                {
                    provider.ApiKey = Redacted;
                }

                if (provider.Headers is { Count: > 0 } headers)
                {
                    provider.Headers = RedactMap(headers);
                }

                if (provider.Options?.Headers is { Count: > 0 } optionHeaders)
                {
                    provider.Options.Headers = RedactMap(optionHeaders);
                }
            }
        }

        if (result.Config.Websearch is { ApiKey.Length: > 0 } websearch)
        {
            websearch.ApiKey = Redacted;
        }

        if (result.Config.Mcp?.Servers is { } servers)
        {
            foreach (var server in servers.Values)
            {
                if (server is null)
                {
                    continue;
                }

                if (server.Headers is { Count: > 0 } headers)
                {
                    server.Headers = RedactMap(headers);
                }

                if (server.Environment is { Count: > 0 } environment)
                {
                    server.Environment = RedactMap(environment);
                }
            }
        }
    }

    private static ResolvedProvider RedactProvider(ResolvedProvider provider) =>
        provider with
        {
            ApiKey = string.IsNullOrEmpty(provider.ApiKey) ? provider.ApiKey : Redacted,
            Headers = provider.Headers is { Count: > 0 } headers ? RedactMap(headers) : provider.Headers,
        };

    private static Dictionary<string, string> RedactMap(IReadOnlyDictionary<string, string> map)
    {
        var copy = new Dictionary<string, string>(map.Count, StringComparer.Ordinal);
        foreach (var (key, value) in map)
        {
            copy[key] = IsSensitiveName(key) ? Redacted : value;
        }

        return copy;
    }

    private static bool IsSensitiveName(string name)
    {
        foreach (var fragment in SensitiveNameFragments)
        {
            if (name.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int MissingValue(string option, TextWriter stderr)
    {
        stderr.WriteLine($"error: {option} requires a value");
        PrintUsage(stderr);
        return 2;
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("Usage:");
        output.WriteLine("  w8 config dump [--json] [--config <path>] [--cwd <path>]");
        output.WriteLine("  w8 config schema");
    }
}
