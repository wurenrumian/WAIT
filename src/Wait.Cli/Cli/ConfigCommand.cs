using System.Text.Json;
using Wait.Cli.Config;

namespace Wait.Cli.Cli;

public sealed class ConfigDumpDto
{
    public IReadOnlyList<ConfigSource> Sources { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public WaitConfig Config { get; init; } = new();
    public CatalogDumpDto Catalog { get; init; } = new();
}

public sealed class CatalogDumpDto
{
    public string? DefaultModelId { get; init; }
    public IReadOnlyList<ResolvedModel> Models { get; init; } = [];
    public IReadOnlyList<ResolvedProvider> Providers { get; init; } = [];
}

public static class ConfigCommand
{
    public static int Run(string[] args, TextWriter output)
    {
        if (args.Length == 0)
        {
            PrintUsage(output);
            return 2;
        }

        switch (args[0])
        {
            case "dump":
                return RunDump(args.AsSpan(1), output);
            case "schema":
                output.WriteLine(ConfigLoader.GenerateSchema());
                return 0;
            default:
                PrintUsage(output);
                return 2;
        }
    }

    private static int RunDump(ReadOnlySpan<string> args, TextWriter output)
    {
        var json = false;
        string? configPath = null;
        string? cwd = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--json")
            {
                json = true;
                continue;
            }

            if (arg == "--config" || arg == "--cwd")
            {
                if (i + 1 >= args.Length)
                {
                    output.WriteLine($"error: {arg} requires a value");
                    PrintUsage(output);
                    return 2;
                }

                var value = args[++i];
                if (arg == "--config")
                {
                    configPath = value;
                }
                else
                {
                    cwd = value;
                }

                continue;
            }

            output.WriteLine($"error: unknown option: {arg}");
            PrintUsage(output);
            return 2;
        }

        var result = ConfigLoader.Load(new ConfigLoadOptions(Cwd: cwd, OverlayPath: configPath));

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
                    Providers = result.Catalog.Providers.Values.ToArray(),
                },
            };
            output.WriteLine(JsonSerializer.Serialize(dto, WaitJsonContext.Compact.ConfigDumpDto));
            return 0;
        }

        output.WriteLine("sources:");
        if (result.Sources.Count == 0)
        {
            output.WriteLine("  (none)");
        }
        else
        {
            foreach (var source in result.Sources)
            {
                output.WriteLine($"  {source.Layer}: {source.Path}");
            }
        }

        output.WriteLine("warnings:");
        if (result.Warnings.Count == 0)
        {
            output.WriteLine("  (none)");
        }
        else
        {
            foreach (var warning in result.Warnings)
            {
                output.WriteLine($"  - {warning}");
            }
        }

        output.WriteLine("config:");
        output.WriteLine(JsonSerializer.Serialize(result.Config, WaitJsonContext.Indented.WaitConfig));
        return 0;
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("Usage:");
        output.WriteLine("  w8 config dump [--json] [--config <path>] [--cwd <path>]");
        output.WriteLine("  w8 config schema");
    }
}
