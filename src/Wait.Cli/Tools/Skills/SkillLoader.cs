using System.Text;
using Wait.Cli.Config;

namespace Wait.Cli.Tools.Skills;

public sealed record SkillInfo(string Name, string Description, string Directory, string SkillFilePath);

/// <summary>
/// Discovers skills under configured roots without reading skill bodies into memory.
/// Metadata comes from SKILL.md front-matter (or the directory name / first body line).
/// </summary>
public static class SkillLoader
{
    public const string SkillFileName = "SKILL.md";

    public static IReadOnlyList<SkillInfo> Discover(IEnumerable<string> roots) => Discover(roots, null);

    /// <summary>Discovers skills using a loaded config's paths and OpenCode skill switches.</summary>
    public static IReadOnlyList<SkillInfo> DiscoverFromConfig(WaitConfig? config, string? cwd = null) =>
        config is null ? [] : Discover(config.Skills ?? [], config.SkillsOptions, cwd);

    /// <summary>
    /// Discovers skills under configured roots, honoring OpenCode <c>skills.disable</c>,
    /// <c>skills.enabled</c> (allow-list) and per-skill <c>disable</c> overrides.
    /// </summary>
    public static IReadOnlyList<SkillInfo> Discover(
        IEnumerable<string> roots,
        SkillsOptionsConfig? options,
        string? cwd = null)
    {
        var results = new List<SkillInfo>();
        if (roots is null || options?.Disable == true)
        {
            return results;
        }

        var allowedNames = options?.Enabled is { } enabled
            ? new HashSet<string>(enabled, StringComparer.OrdinalIgnoreCase)
            : null;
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

            var canonicalRoot = PermissionEngine.ResolveLinks(fullRoot);
            var candidates = new List<string>();
            var rootSkillFile = Path.Combine(fullRoot, SkillFileName);
            if (File.Exists(rootSkillFile) && IsSafeSkillFile(rootSkillFile, canonicalRoot))
            {
                candidates.Add(fullRoot);
            }
            else
            {
                try
                {
                    var subDirectories = Directory.GetDirectories(fullRoot);
                    Array.Sort(subDirectories, StringComparer.Ordinal);
                    foreach (var subDirectory in subDirectories)
                    {
                        if (IsReparsePoint(subDirectory))
                        {
                            continue;
                        }

                        var candidateFile = Path.Combine(subDirectory, SkillFileName);
                        if (File.Exists(candidateFile) && IsSafeSkillFile(candidateFile, canonicalRoot))
                        {
                            candidates.Add(subDirectory);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Ignore unreadable roots.
                }
            }

            foreach (var directory in candidates)
            {
                var info = TryReadSkill(directory, canonicalRoot);
                if (info is null)
                {
                    continue;
                }

                if (allowedNames is not null && !allowedNames.Contains(info.Name))
                {
                    continue;
                }

                if (IsSkillDisabled(options, info.Name))
                {
                    continue;
                }

                if (seenNames.Add(info.Name))
                {
                    results.Add(info);
                }
            }
        }

        return results;
    }

    private static bool IsSkillDisabled(SkillsOptionsConfig? options, string skillName)
    {
        var entries = options?.Entries;
        if (entries is null || entries.Count == 0)
        {
            return false;
        }

        if (entries.TryGetValue(skillName, out var exact))
        {
            return exact?.IsDisabled == true;
        }

        foreach (var (name, entry) in entries)
        {
            if (name.Equals(skillName, StringComparison.OrdinalIgnoreCase))
            {
                return entry?.IsDisabled == true;
            }
        }

        return false;
    }

    /// <summary>Reads the SKILL.md body with the front-matter block removed.</summary>
    public static string? ReadSkillBody(SkillInfo skill)
    {
        if (skill is null || string.IsNullOrWhiteSpace(skill.SkillFilePath) || string.IsNullOrWhiteSpace(skill.Directory))
        {
            return null;
        }

        // Re-verify right before reading so a symlink swapped in after discovery cannot escape
        // the skill directory and bypass read/external_directory permission checks.
        if (IsReparsePoint(skill.Directory) || !IsSafeSkillFile(skill.SkillFilePath, PermissionEngine.ResolveLinks(skill.Directory)))
        {
            return null;
        }

        return MarkdownFrontMatter.ReadBody(skill.SkillFilePath);
    }

    private static bool IsSafeSkillFile(string skillFilePath, string canonicalRoot)
    {
        if (IsReparsePoint(skillFilePath))
        {
            return false;
        }

        var parentDir = Path.GetDirectoryName(skillFilePath);
        if (!string.IsNullOrEmpty(parentDir) && IsReparsePoint(parentDir) &&
            !string.Equals(
                Path.TrimEndingDirectorySeparator(PermissionEngine.ResolveLinks(parentDir)),
                Path.TrimEndingDirectorySeparator(canonicalRoot),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return false;
        }

        var resolved = PermissionEngine.ResolveLinks(skillFilePath);
        return PermissionEngine.IsInsideRoot(resolved, canonicalRoot);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static SkillInfo? TryReadSkill(string directory, string canonicalRoot)
    {
        var skillFile = Path.Combine(directory, SkillFileName);
        if (!IsSafeSkillFile(skillFile, canonicalRoot))
        {
            return null;
        }

        try
        {
            var metadata = MarkdownFrontMatter.ReadMetadataOnly(skillFile);
            var directoryName = Path.GetFileName(
                directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var name = metadata.Values.TryGetValue("name", out var rawName) && !string.IsNullOrWhiteSpace(rawName)
                ? rawName.Trim()
                : directoryName;

            string description;
            if (metadata.HasFrontMatter)
            {
                description = metadata.Values.TryGetValue("description", out var rawDescription)
                    ? rawDescription.Trim()
                    : string.Empty;
            }
            else
            {
                description = metadata.FirstBodyLine?.Trim() ?? string.Empty;
            }

            return new SkillInfo(name, description, directory, skillFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>Minimal YAML front-matter reader shared by skills and custom commands.</summary>
internal static class MarkdownFrontMatter
{
    internal sealed record Metadata(
        bool HasFrontMatter,
        IReadOnlyDictionary<string, string> Values,
        string? FirstBodyLine);

    private static readonly IReadOnlyDictionary<string, string> EmptyValues =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Streams from the top of the file and stops once front-matter and the first body line are read.</summary>
    public static Metadata ReadMetadataOnly(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        var firstLine = reader.ReadLine();
        if (firstLine is null)
        {
            return new Metadata(false, EmptyValues, null);
        }

        if (firstLine.Trim() != "---")
        {
            var firstBody = FirstNonEmpty(firstLine, reader);
            return new Metadata(false, EmptyValues, firstBody);
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string? blockKey = null;
        var blockStyle = '>';
        var blockKeyIndent = 0;
        var blockIndent = -1;
        var blockLines = new List<string>();
        var closed = false;
        string? firstBodyLine = null;
        string? firstNonEmptyLine = null;

        void FinalizeBlock()
        {
            if (blockKey is null)
            {
                return;
            }

            values[blockKey] = blockStyle == '|'
                ? JoinLiteral(blockLines)
                : JoinFolded(blockLines);
            blockKey = null;
            blockLines.Clear();
            blockIndent = -1;
        }

        string? pendingLine = null;
        while (true)
        {
            var line = pendingLine ?? reader.ReadLine();
            pendingLine = null;
            if (line is null)
            {
                break;
            }

            if (line.Trim() == "---")
            {
                FinalizeBlock();
                closed = true;
                break;
            }

            if (firstNonEmptyLine is null && !string.IsNullOrWhiteSpace(line))
            {
                firstNonEmptyLine = line.Trim();
            }

            if (blockKey is not null)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    blockLines.Add(string.Empty);
                    continue;
                }

                var indent = LeadingWhitespace(line);
                if (indent <= blockKeyIndent)
                {
                    FinalizeBlock();
                    pendingLine = line;
                    continue;
                }

                if (blockIndent < 0)
                {
                    blockIndent = indent;
                }

                blockLines.Add(line.Length >= blockIndent ? line[blockIndent..] : line.TrimStart());
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            if (key.Length == 0)
            {
                continue;
            }

            var rawValue = line[(colon + 1)..].Trim();
            if (rawValue.Length == 0)
            {
                values[key] = string.Empty;
                continue;
            }

            if (IsBlockIndicator(rawValue, out var style))
            {
                FinalizeBlock();
                blockKey = key;
                blockStyle = style;
                blockKeyIndent = LeadingWhitespace(line);
                blockIndent = -1;
                blockLines.Clear();
                continue;
            }

            values[key] = Unquote(rawValue);
        }

        if (!closed)
        {
            // Unterminated front-matter: treat the file as plain markdown.
            return new Metadata(false, EmptyValues, firstNonEmptyLine);
        }

        // For custom commands that only have front-matter metadata we still need the first
        // non-empty body line; read at most until the first non-empty line.
        while (true)
        {
            var line = reader.ReadLine();
            if (line is null)
            {
                break;
            }

            if (!string.IsNullOrWhiteSpace(line))
            {
                firstBodyLine = line.Trim();
                break;
            }
        }

        return new Metadata(true, values, firstBodyLine);
    }

    /// <summary>Reads the whole file and returns everything after the front-matter block.</summary>
    public static string? ReadBody(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        var firstLineEnd = IndexOfLineBreak(text, 0, out var afterFirst);
        var firstLine = firstLineEnd < 0 ? text : text[..firstLineEnd];
        if (firstLine.Trim() != "---")
        {
            return text;
        }

        var position = afterFirst;
        while (position < text.Length)
        {
            var lineEnd = IndexOfLineBreak(text, position, out var after);
            var line = lineEnd < 0 ? text[position..] : text[position..lineEnd];
            if (line.Trim() == "---")
            {
                return after <= text.Length ? text[after..] : string.Empty;
            }

            if (lineEnd < 0)
            {
                break;
            }

            position = after;
        }

        // Unterminated front-matter: treat the whole text as body.
        return text;
    }

    private static int IndexOfLineBreak(string text, int start, out int next)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                next = i + 1 < text.Length && text[i + 1] == '\n' ? i + 2 : i + 1;
                return i;
            }

            if (text[i] == '\n')
            {
                next = i + 1;
                return i;
            }
        }

        next = text.Length;
        return -1;
    }

    private static string? FirstNonEmpty(string firstLine, StreamReader reader)
    {
        if (!string.IsNullOrWhiteSpace(firstLine))
        {
            return firstLine.Trim();
        }

        while (true)
        {
            var line = reader.ReadLine();
            if (line is null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(line))
            {
                return line.Trim();
            }
        }
    }

    private static bool IsBlockIndicator(string value, out char style)
    {
        style = '>';
        if (value.Length == 0 || (value[0] != '|' && value[0] != '>'))
        {
            return false;
        }

        if (value.Length == 1)
        {
            style = value[0];
            return true;
        }

        if (value.Length == 2 && (value[1] == '-' || value[1] == '+'))
        {
            style = value[0];
            return true;
        }

        return false;
    }

    private static string JoinLiteral(List<string> lines)
    {
        var end = lines.Count;
        while (end > 0 && lines[end - 1].Length == 0)
        {
            end--;
        }

        if (end == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < end; i++)
        {
            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append(lines[i]);
        }

        return sb.ToString();
    }

    private static string JoinFolded(List<string> lines)
    {
        var sb = new StringBuilder();
        var hasContent = false;
        var pendingNewline = false;
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                if (hasContent)
                {
                    pendingNewline = true;
                }

                continue;
            }

            if (hasContent)
            {
                sb.Append(pendingNewline ? '\n' : ' ');
            }

            sb.Append(line);
            hasContent = true;
            pendingNewline = false;
        }

        return sb.ToString();
    }

    private static int LeadingWhitespace(string line)
    {
        var count = 0;
        while (count < line.Length && (line[count] == ' ' || line[count] == '\t'))
        {
            count++;
        }

        return count;
    }

    private static string Unquote(string value)
    {
        if (value.Length < 2)
        {
            return value;
        }

        if (value[0] == '"' && value[^1] == '"')
        {
            var inner = value[1..^1];
            if (!inner.Contains('\\'))
            {
                return inner;
            }

            var sb = new StringBuilder(inner.Length);
            for (var i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '\\' && i + 1 < inner.Length)
                {
                    var next = inner[++i];
                    sb.Append(next switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        '"' => '"',
                        '\\' => '\\',
                        _ => next,
                    });
                }
                else
                {
                    sb.Append(inner[i]);
                }
            }

            return sb.ToString();
        }

        if (value[0] == '\'' && value[^1] == '\'')
        {
            return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        return value;
    }
}
