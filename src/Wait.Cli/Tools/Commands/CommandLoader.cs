using Wait.Cli.Config;
using Wait.Cli.Tools.Skills;

namespace Wait.Cli.Tools.Commands;

/// <summary>
/// Custom slash command metadata. <see cref="Template"/> holds an inline config template
/// (<c>command.&lt;name&gt;.template</c>), which takes precedence over the markdown file body.
/// </summary>
public sealed record CommandInfo(
    string Name,
    string Description,
    string FilePath,
    string? Template = null,
    string? Agent = null,
    string? Model = null,
    bool Subtask = false);

/// <summary>Discovers custom slash commands from markdown files under configured roots.</summary>
public static class CommandLoader
{
    public static IReadOnlyList<CommandInfo> Discover(IEnumerable<string> roots) => Discover(roots, null);

    /// <summary>Discovers directory commands and applies config-level OpenCode <c>command</c> definitions.</summary>
    public static IReadOnlyList<CommandInfo> DiscoverFromConfig(WaitConfig? config, string? cwd = null) =>
        config is null ? [] : Discover(config.Commands ?? [], config.Command, cwd);

    /// <summary>
    /// Discovers markdown commands under <paramref name="roots"/> and merges the OpenCode
    /// <c>command</c> map: a config entry overrides a same-name directory command (its template
    /// wins in <see cref="ReadTemplate"/>) and config-only commands are appended by name.
    /// </summary>
    public static IReadOnlyList<CommandInfo> Discover(
        IEnumerable<string> roots,
        IReadOnlyDictionary<string, CommandConfig>? configCommands,
        string? cwd = null)
    {
        var results = new List<CommandInfo>();
        if (roots is not null)
        {
            DiscoverRoots(roots, results, cwd);
        }

        if (configCommands is { Count: > 0 })
        {
            ApplyConfigCommands(results, configCommands);
        }

        return results;
    }

    private static void DiscoverRoots(IEnumerable<string> roots, List<CommandInfo> results, string? cwd)
    {
        if (roots is null)
        {
            return;
        }

        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string fullRoot;
            try
            {
                fullRoot = string.IsNullOrWhiteSpace(cwd)
                    ? Path.GetFullPath(root)
                    : Path.GetFullPath(root, cwd);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!Directory.Exists(fullRoot))
            {
                continue;
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(fullRoot, "*.md", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            Array.Sort(files, StringComparer.Ordinal);
            foreach (var file in files)
            {
                if (!file.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = Path.GetFileNameWithoutExtension(file);
                if (string.IsNullOrEmpty(name) || !seenNames.Add(name))
                {
                    continue;
                }

                var description = ReadDescription(file);
                results.Add(new CommandInfo(name, description, file));
            }
        }
    }

    private static void ApplyConfigCommands(
        List<CommandInfo> results,
        IReadOnlyDictionary<string, CommandConfig> configCommands)
    {
        var ordered = configCommands
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToArray();

        foreach (var (name, def) in ordered)
        {
            var description = string.IsNullOrWhiteSpace(def.Description)
                ? FirstTemplateLine(def.Template)
                : def.Description!.Trim();

            var existingIndex = results.FindIndex(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                var existing = results[existingIndex];
                results[existingIndex] = existing with
                {
                    Name = string.Equals(existing.Name, name, StringComparison.Ordinal) ? existing.Name : name,
                    Description = description.Length > 0 ? description : existing.Description,
                    Template = def.Template,
                    Agent = def.Agent,
                    Model = def.Model,
                    Subtask = def.Subtask ?? false,
                };
            }
            else
            {
                results.Add(new CommandInfo(
                    name,
                    description,
                    string.Empty,
                    def.Template,
                    def.Agent,
                    def.Model,
                    def.Subtask ?? false));
            }
        }
    }

    private static string FirstTemplateLine(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return string.Empty;
        }

        foreach (var line in template.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return string.Empty;
    }

    /// <summary>Reads the command markdown template (front-matter stripped). Returns null if unreadable.</summary>
    public static string? ReadTemplate(CommandInfo command)
    {
        if (command is null)
        {
            return null;
        }

        if (command.Template is not null)
        {
            return command.Template;
        }

        if (string.IsNullOrWhiteSpace(command.FilePath))
        {
            return null;
        }

        return MarkdownFrontMatter.ReadBody(command.FilePath);
    }

    private static string ReadDescription(string file)
    {
        try
        {
            var metadata = MarkdownFrontMatter.ReadMetadataOnly(file);
            if (metadata.HasFrontMatter &&
                metadata.Values.TryGetValue("description", out var description) &&
                !string.IsNullOrWhiteSpace(description))
            {
                return description.Trim();
            }

            return metadata.FirstBodyLine?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }
}
