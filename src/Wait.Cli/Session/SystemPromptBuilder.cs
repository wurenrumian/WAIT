using System.Text;
using Wait.Cli.Config;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;

namespace Wait.Cli.Session;

/// <summary>Builds the deterministic system prompt from config, project files and launch context.</summary>
public static class SystemPromptBuilder
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string Build(
        WaitConfig config,
        SessionLaunchContext launch,
        string cwd,
        ShellPlan shell,
        IReadOnlyList<SkillInfo> skills,
        IReadOnlyList<string> mcpServers,
        IReadOnlyList<CommandInfo>? commands = null,
        Action<string>? onWarning = null)
    {
        config ??= new WaitConfig();
        var sections = new List<string>
        {
            BuildBaseSection(cwd ?? string.Empty, shell),
        };

        var projectSection = BuildProjectInstructions(config, cwd ?? string.Empty, onWarning);
        if (projectSection is not null)
        {
            sections.Add(projectSection);
        }

        var agentSection = BuildAgentSection(config);
        if (agentSection is not null)
        {
            sections.Add(agentSection);
        }

        var appendSection = BuildAppendedSection(launch);
        if (appendSection is not null)
        {
            sections.Add(appendSection);
        }

        if (skills is { Count: > 0 })
        {
            sections.Add(BuildSkillsSection(skills));
        }

        if (mcpServers is { Count: > 0 })
        {
            sections.Add(BuildMcpSection(mcpServers));
        }

        if (commands is { Count: > 0 })
        {
            sections.Add(BuildCommandsSection(commands));
        }

        return string.Join("\n\n", sections).Trim();
    }

    private static string BuildBaseSection(string cwd, ShellPlan? shell)
    {
        var kind = string.IsNullOrWhiteSpace(shell?.Kind) ? "auto" : shell!.Kind;
        var syntax = kind.ToLowerInvariant() switch
        {
            "git-bash" or "bash" or "sh" or "zsh" or "posix" => "POSIX shell syntax",
            "cmd" or "cmd.exe" => "cmd.exe syntax",
            "powershell" or "pwsh" => "PowerShell syntax",
            _ => "the syntax of the configured shell",
        };

        var sb = new StringBuilder(512);
        sb.Append("You are WAIT (w8), a coding agent.\n");
        sb.Append("Current working directory: ").Append(cwd).Append('\n');
        sb.Append("Current shell: ").Append(kind).Append(" (").Append(syntax)
            .Append("). Write commands using ").Append(syntax)
            .Append("; do not assume any other shell is available.\n");
        sb.Append("Tool notes:\n");
        sb.Append("- Large tool outputs are truncated and saved to local://<N>.log; use the read tool with path: \"local://<N>.log\" to read the full output.\n");
        sb.Append("- The shell tool runs one-shot commands (no persistent process).\n");
        sb.Append("- read returns up to 2000 lines or 50 KiB per page by default (directory paths list entries); pass offset/limit to page.\n");
        sb.Append("- Use edit or write to modify files.");
        return sb.ToString();
    }

    private static string? BuildProjectInstructions(WaitConfig config, string cwd, Action<string>? onWarning = null)
    {
        var blocks = new List<string>();
        var seen = new HashSet<string>(PathComparer);

        string fullCwd = cwd;
        if (!string.IsNullOrWhiteSpace(cwd))
        {
            try
            {
                fullCwd = Path.GetFullPath(cwd);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                fullCwd = cwd;
            }
        }

        // AGENTS.md / WAIT.md: prefer the nearest directory that has either, reading every
        // existing file at that level (cwd first, otherwise the first ancestor hit).
        if (!string.IsNullOrWhiteSpace(fullCwd) && Directory.Exists(fullCwd))
        {
            var directory = fullCwd;
            while (!string.IsNullOrEmpty(directory))
            {
                var found = new List<string>(2);
                foreach (var fileName in new[] { "AGENTS.md", "WAIT.md" })
                {
                    var candidate = Path.Combine(directory, fileName);
                    if (File.Exists(candidate))
                    {
                        found.Add(candidate);
                    }
                }

                if (found.Count > 0)
                {
                    foreach (var file in found)
                    {
                        AddInstructionBlock(blocks, seen, file, fullCwd);
                    }

                    break;
                }

                var parent = Directory.GetParent(directory)?.FullName;
                if (parent is null || string.Equals(parent, directory, PathComparison))
                {
                    break;
                }

                directory = parent;
            }
        }

        if (config.Instructions is { Count: > 0 } && !string.IsNullOrWhiteSpace(cwd))
        {
            foreach (var pattern in config.Instructions)
            {
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    continue;
                }

                var matched = false;
                foreach (var file in ExpandInstructionPattern(pattern, fullCwd))
                {
                    matched = true;
                    AddInstructionBlock(blocks, seen, file, fullCwd);
                }

                if (!matched)
                {
                    onWarning?.Invoke($"instructions pattern matched no files: {pattern}");
                }
            }
        }

        return blocks.Count == 0 ? null : string.Join("\n\n", blocks);
    }

    private static void AddInstructionBlock(List<string> blocks, HashSet<string> seen, string file, string cwd)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(file);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        if (!seen.Add(fullPath))
        {
            return;
        }

        string content;
        try
        {
            if (!File.Exists(fullPath))
            {
                return;
            }

            content = File.ReadAllText(fullPath).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (content.Length == 0)
        {
            return;
        }

        var relative = NormalizeRelative(cwd, fullPath);
        blocks.Add($"# {Path.GetFileName(fullPath)} ({relative})\n\n{content}");
    }

    private static string? BuildAgentSection(WaitConfig config)
    {
        var agentName = string.IsNullOrWhiteSpace(config.DefaultAgent) ? "build" : config.DefaultAgent.Trim();
        AgentConfig? agent = null;
        if (config.Agents is not null && !config.Agents.TryGetValue(agentName, out agent))
        {
            foreach (var (key, value) in config.Agents)
            {
                if (key.Equals(agentName, StringComparison.OrdinalIgnoreCase))
                {
                    agent = value;
                    break;
                }
            }
        }

        if (agent is { IsAvailable: true } && !string.IsNullOrWhiteSpace(agent.System))
        {
            return $"# Agent instructions\n\n{agent.System.Trim()}";
        }

        return null;
    }

    private static string? BuildAppendedSection(SessionLaunchContext? launch)
    {
        var path = launch?.AppendSystemPromptFile;
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var text = File.ReadAllText(path).Trim();
            return text.Length == 0 ? null : $"# Appended system prompt\n\n{text}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string BuildSkillsSection(IReadOnlyList<SkillInfo> skills)
    {
        var sb = new StringBuilder();
        sb.Append("# Skills\n");
        sb.Append("When using a skill, read its SKILL.md body and disclose details progressively on demand.\n");
        foreach (var skill in skills)
        {
            var description = SanitizeLine(skill.Description);
            sb.Append("- ").Append(skill.Name).Append(": ").Append(description)
                .Append("（skill: ").Append(skill.Name).Append("）\n");
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildMcpSection(IReadOnlyList<string> mcpServers)
    {
        var sb = new StringBuilder();
        sb.Append("# MCP servers\n");
        foreach (var server in mcpServers)
        {
            sb.Append("- ").Append(server).Append('\n');
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildCommandsSection(IReadOnlyList<CommandInfo> commands)
    {
        var sb = new StringBuilder();
        sb.Append("# Commands\n");
        foreach (var command in commands)
        {
            sb.Append("- /").Append(command.Name).Append(": ")
                .Append(SanitizeLine(command.Description)).Append('\n');
        }

        return sb.ToString().TrimEnd();
    }

    private static string SanitizeLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
    }

    private static string NormalizeRelative(string cwd, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(cwd))
        {
            return fullPath.Replace('\\', '/');
        }

        try
        {
            var relative = Path.GetRelativePath(cwd, fullPath);
            return relative.Replace('\\', '/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return fullPath.Replace('\\', '/');
        }
    }

    private static string ExpandHomeInPattern(string pattern)
    {
        if (pattern != "~" &&
            !pattern.StartsWith("~/", StringComparison.Ordinal) &&
            !pattern.StartsWith("~\\", StringComparison.Ordinal))
        {
            return pattern;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Environment.GetEnvironmentVariable("HOME") ?? Environment.GetEnvironmentVariable("USERPROFILE") ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(home))
        {
            return pattern;
        }

        return pattern.Length == 1 ? home : Path.Combine(home, pattern[2..]);
    }

    private static IEnumerable<string> ExpandInstructionPattern(string pattern, string cwd)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            yield break;
        }

        pattern = ExpandHomeInPattern(pattern);

        string fullPattern;
        try
        {
            fullPattern = Path.IsPathRooted(pattern)
                ? Path.GetFullPath(pattern)
                : Path.GetFullPath(Path.Combine(cwd, pattern));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            yield break;
        }

        if (!HasWildcard(fullPattern))
        {
            if (File.Exists(fullPattern))
            {
                if (IsInstructionExtension(fullPattern))
                {
                    yield return fullPattern;
                }

                yield break;
            }

            if (Directory.Exists(fullPattern))
            {
                foreach (var file in EnumerateInstructionFiles(fullPattern, topOnly: true))
                {
                    yield return file;
                }
            }

            yield break;
        }

        // Split the absolute pattern into its non-wildcard directory prefix and the remaining
        // glob suffix, then match candidate files relative to that prefix directory.
        var root = Path.GetPathRoot(fullPattern) ?? string.Empty;
        var remainder = fullPattern[root.Length..];
        var segments = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var prefixSegments = new List<string>();
        var suffixSegments = new List<string>();
        var wildcardSeen = false;
        foreach (var segment in segments)
        {
            if (!wildcardSeen && !HasWildcard(segment))
            {
                prefixSegments.Add(segment);
            }
            else
            {
                wildcardSeen = true;
                suffixSegments.Add(segment);
            }
        }

        if (suffixSegments.Count == 0)
        {
            yield break;
        }

        var baseDirectory = root;
        foreach (var prefix in prefixSegments)
        {
            baseDirectory = Path.Combine(baseDirectory, prefix);
        }

        if (!Directory.Exists(baseDirectory))
        {
            yield break;
        }

        var suffixPattern = string.Join('/', suffixSegments);
        var recursive = suffixPattern.Contains("**", StringComparison.Ordinal) ||
                        suffixPattern.Contains('/', StringComparison.Ordinal);

        var matches = new List<string>();
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(
                baseDirectory,
                "*",
                recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        var scanned = 0;
        try
        {
            foreach (var file in files)
            {
                if (++scanned > 10000)
                {
                    break;
                }

                if (!IsInstructionExtension(file))
                {
                    continue;
                }

                var relative = Path.GetRelativePath(baseDirectory, file).Replace('\\', '/');
                if (GlobMatch(suffixPattern, relative))
                {
                    matches.Add(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Return whatever was matched before the unreadable directory.
        }

        matches.Sort(StringComparer.Ordinal);
        foreach (var match in matches)
        {
            yield return match;
        }
    }

    private static IEnumerable<string> EnumerateInstructionFiles(string directory, bool topOnly)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(
                directory,
                "*",
                topOnly ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        Array.Sort(files, StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (IsInstructionExtension(file))
            {
                yield return file;
            }
        }
    }

    private static bool IsInstructionExtension(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".txt", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasWildcard(string value) =>
        value.Contains('*', StringComparison.Ordinal) || value.Contains('?', StringComparison.Ordinal);

    private static bool GlobMatch(string pattern, string relativePath)
    {
        var ignoreCase = OperatingSystem.IsWindows();
        var patternSegments = pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var pathSegments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return MatchSegments(patternSegments, 0, pathSegments, 0, ignoreCase);
    }

    private static bool MatchSegments(string[] pattern, int patternIndex, string[] path, int pathIndex, bool ignoreCase)
    {
        while (patternIndex < pattern.Length)
        {
            var segment = pattern[patternIndex];
            if (segment == "**")
            {
                while (patternIndex < pattern.Length && pattern[patternIndex] == "**")
                {
                    patternIndex++;
                }

                if (patternIndex == pattern.Length)
                {
                    return true;
                }

                for (var skip = pathIndex; skip <= path.Length; skip++)
                {
                    if (MatchSegments(pattern, patternIndex, path, skip, ignoreCase))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (pathIndex >= path.Length)
            {
                return false;
            }

            if (!MatchSegment(segment, path[pathIndex], ignoreCase))
            {
                return false;
            }

            patternIndex++;
            pathIndex++;
        }

        return pathIndex == path.Length;
    }

    private static bool MatchSegment(string pattern, string text, bool ignoreCase)
    {
        var p = 0;
        var t = 0;
        var star = -1;
        var mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length &&
                (pattern[p] == '?' || CharsEqual(pattern[p], text[t], ignoreCase)))
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    private static bool CharsEqual(char a, char b, bool ignoreCase) =>
        ignoreCase
            ? char.ToUpperInvariant(a) == char.ToUpperInvariant(b)
            : a == b;
}
