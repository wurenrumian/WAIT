using Wait.Cli.Tools.Skills;

namespace Wait.Cli.Tools.Commands;

public sealed record CommandInfo(string Name, string Description, string FilePath);

/// <summary>Discovers custom slash commands from markdown files under configured roots.</summary>
public static class CommandLoader
{
    public static IReadOnlyList<CommandInfo> Discover(IEnumerable<string> roots)
    {
        var results = new List<CommandInfo>();
        if (roots is null)
        {
            return results;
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
                fullRoot = Path.GetFullPath(root);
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

        return results;
    }

    /// <summary>Reads the command markdown template (front-matter stripped). Returns null if unreadable.</summary>
    public static string? ReadTemplate(CommandInfo command)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.FilePath))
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
