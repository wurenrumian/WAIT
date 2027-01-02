using System.Text;
using Wait.Cli.Config;

namespace Wait.Cli.Session;

/// <summary>One instruction file to be inlined into the prompt's <c>&lt;repo-rules&gt;</c> block.</summary>
public sealed record PromptContextFile(string Path, string Content);

/// <summary>Discovered prompt inputs: instruction files, literal/template overrides and the append prompt.</summary>
public sealed record PromptSources(
    IReadOnlyList<PromptContextFile> ContextFiles,
    string? LiteralSystemPrompt,
    string? TemplateSystemPrompt,
    string? AppendPrompt);

/// <summary>
/// Discovery for the system prompt: layered AGENTS.md/WAIT.md instruction files (user global →
/// ancestors far→near → <c>instructions</c> globs), <c>@path</c> import expansion, and the
/// <c>SYSTEM.md</c> / <c>SYSTEM_TEMPLATE.md</c> / <c>APPEND_SYSTEM.md</c> override files under
/// project <c>.wait/</c> directories and the user config directory (<c>~/.config/wait/</c>).
/// </summary>
public static class SystemPromptSources
{
    private const int MaxAtImportDepth = 5;
    private const int MaxAtImportExpansions = 256;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string? ResolveUserHome()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            return profile;
        }

        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(home))
        {
            return home;
        }

        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        return string.IsNullOrWhiteSpace(userProfile) ? null : userProfile;
    }

    public static PromptSources Discover(
        WaitConfig config,
        string cwd,
        string? userHome,
        Action<string>? onWarning = null,
        bool untrustedProject = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        var home = string.IsNullOrWhiteSpace(userHome) ? ResolveUserHome() : userHome!.Trim();
        var fullCwd = TryGetFullPath(cwd) ?? cwd ?? string.Empty;
        var configDir = string.IsNullOrWhiteSpace(home) ? null : Path.Combine(home, ".config", "wait");

        var files = new List<(string FullPath, string DisplayPath, string Content)>();
        var seen = new HashSet<string>(PathComparer);

        void AddFile(string fullPath, string displayPath, string content)
        {
            var normalized = TryGetFullPath(fullPath) ?? fullPath;
            if (!seen.Add(normalized))
            {
                return;
            }

            var expanded = ExpandAtImports(content.Trim(), normalized, home).Trim();
            if (expanded.Length > 0)
            {
                files.Add((normalized, displayPath, expanded));
            }
        }

        // 1. User-level global instruction file.
        if (configDir is not null)
        {
            var userAgents = Path.Combine(configDir, "AGENTS.md");
            if (File.Exists(userAgents) && TryReadText(userAgents) is { } userContent && userContent.Trim().Length > 0)
            {
                AddFile(userAgents, "~/.config/wait/AGENTS.md", userContent);
            }
        }

        // 2. Project ancestors, farthest first: AGENTS.md, WAIT.md, .wait/AGENTS.md.
        // --untrusted-project skips every file supplied by the project.
        if (!untrustedProject)
        {
            var ancestors = AncestorDirectories(fullCwd, home);
            foreach (var dir in ancestors)
            {
                foreach (var candidate in new[]
                         {
                             Path.Combine(dir, "AGENTS.md"),
                             Path.Combine(dir, "WAIT.md"),
                             Path.Combine(dir, ".wait", "AGENTS.md"),
                         })
                {
                    if (!File.Exists(candidate))
                    {
                        continue;
                    }

                    if (TryReadText(candidate) is { } content && content.Trim().Length > 0)
                    {
                        AddFile(candidate, FormatPromptPath(fullCwd, candidate), content);
                    }
                }
            }
        }

        // 3. Explicit instructions config patterns (after discovered files, config order).
        // Under --untrusted-project, skip any file that resolves inside the untrusted workspace so
        // a user-level relative glob (e.g. "CLAUDE.md" or "docs/*.md") cannot pull project files.
        if (config.Instructions is { Count: > 0 })
        {
            var normalizedCwd = Path.TrimEndingDirectorySeparator(PermissionEngine.ResolveLinks(fullCwd));
            var pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            foreach (var pattern in config.Instructions)
            {
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    continue;
                }

                var matched = false;
                foreach (var file in ExpandInstructionPattern(pattern, fullCwd, home))
                {
                    if (untrustedProject && IsPathInsideDirectory(file, normalizedCwd, pathComparison))
                    {
                        continue;
                    }

                    matched = true;
                    if (TryReadText(file) is { } content && content.Trim().Length > 0)
                    {
                        AddFile(file, FormatPromptPath(fullCwd, file), content);
                    }
                }

                if (!matched && !untrustedProject)
                {
                    onWarning?.Invoke($"instructions pattern matched no files: {pattern}");
                }
            }
        }

        var contextFiles = DedupeContained(files)
            .Select(entry => new PromptContextFile(entry.DisplayPath, entry.Content))
            .ToList();

        // 4. SYSTEM.md / SYSTEM_TEMPLATE.md override: project beats user; within a scope literal beats template.
        string? literal = null;
        string? template = null;
        List<string> projectConfigDirs = untrustedProject
            ? []
            : AncestorDirectories(fullCwd, home)
                .Select(dir => Path.Combine(dir, ".wait"))
                .Reverse() // nearest first
                .Where(Directory.Exists)
                .ToList();

        var projectLiteralPath = FindFirst(projectConfigDirs.Select(dir => Path.Combine(dir, "SYSTEM.md")));
        var projectTemplatePath = projectLiteralPath is null
            ? FindFirst(projectConfigDirs.Select(dir => Path.Combine(dir, "SYSTEM_TEMPLATE.md")))
            : null;
        if (projectLiteralPath is not null && TryReadText(projectLiteralPath) is { } projectLiteralText && projectLiteralText.Trim().Length > 0)
        {
            literal = ExpandAtImports(projectLiteralText.Trim(), projectLiteralPath, home).Trim();
        }
        else if (projectTemplatePath is not null && TryReadText(projectTemplatePath) is { } projectTemplateText && projectTemplateText.Trim().Length > 0)
        {
            template = projectTemplateText;
        }
        else
        {
            var userLiteralPath = FindOptional(configDir, "SYSTEM.md");
            if (userLiteralPath is not null && TryReadText(userLiteralPath) is { } userLiteralText && userLiteralText.Trim().Length > 0)
            {
                literal = ExpandAtImports(userLiteralText.Trim(), userLiteralPath, home).Trim();
            }
            else
            {
                var userTemplatePath = FindOptional(configDir, "SYSTEM_TEMPLATE.md");
                if (userTemplatePath is not null && TryReadText(userTemplatePath) is { } userTemplateText && userTemplateText.Trim().Length > 0)
                {
                    template = userTemplateText;
                }
            }
        }

        // 5. APPEND_SYSTEM.md: nearest project config dir, else user config dir.
        var appendPath = FindFirst(projectConfigDirs.Select(dir => Path.Combine(dir, "APPEND_SYSTEM.md")))
            ?? FindOptional(configDir, "APPEND_SYSTEM.md");
        string? appendPrompt = null;
        if (appendPath is not null && TryReadText(appendPath) is { } appendText && appendText.Trim().Length > 0)
        {
            appendPrompt = ExpandAtImports(appendText.Trim(), appendPath, home).Trim();
        }

        return new PromptSources(contextFiles, literal, template, appendPrompt);
    }

    // ------------------------------------------------------------------ path ordering

    private static bool IsPathInsideDirectory(string filePath, string normalizedRoot, StringComparison comparison)
    {
        try
        {
            var resolved = Path.TrimEndingDirectorySeparator(PermissionEngine.ResolveLinks(Path.GetFullPath(filePath)));
            if (resolved.Equals(normalizedRoot, comparison))
            {
                return true;
            }

            if (normalizedRoot.Length == 0)
            {
                return true;
            }

            return resolved.Length > normalizedRoot.Length &&
                   resolved.StartsWith(normalizedRoot, comparison) &&
                   (resolved[normalizedRoot.Length] == Path.DirectorySeparatorChar ||
                    resolved[normalizedRoot.Length] == Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Directories from the outermost ancestor down to cwd (home boundary excluded).</summary>
    private static List<string> AncestorDirectories(string fullCwd, string? home)
    {
        var dirs = new List<string>();
        if (string.IsNullOrWhiteSpace(fullCwd) || !Directory.Exists(fullCwd))
        {
            return dirs;
        }

        string? boundary = null;
        var includeBoundary = true;
        var strippedCwd = fullCwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var fullHome = TryGetFullPath(home)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrWhiteSpace(fullHome) &&
                (strippedCwd.Equals(fullHome, PathComparison) || IsWithin(fullHome, strippedCwd)))
            {
                boundary = fullHome;
                includeBoundary = false;
            }
        }

        if (boundary is null)
        {
            var root = Path.GetPathRoot(fullCwd);
            if (!string.IsNullOrEmpty(root))
            {
                var trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                boundary = trimmedRoot.Length > 0 ? trimmedRoot : root;
            }
            else
            {
                boundary = fullCwd;
            }
        }

        var current = strippedCwd;
        while (!string.IsNullOrEmpty(current))
        {
            var atBoundary = current.Equals(boundary, PathComparison);
            var isProjectRoot = current.Equals(strippedCwd, PathComparison);
            var name = Path.GetFileName(current);
            var isConfigDir = name.StartsWith('.') && !isProjectRoot;
            if (!isConfigDir && (!atBoundary || includeBoundary))
            {
                dirs.Add(current);
            }

            if (atBoundary)
            {
                break;
            }

            var parent = Directory.GetParent(current)?.FullName;
            if (parent is null || parent.Equals(current, PathComparison))
            {
                break;
            }

            current = parent;
        }

        dirs.Reverse();
        return dirs;
    }

    private static bool IsWithin(string root, string path)
    {
        var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(normalizedRoot, PathComparison);
    }

    private static string FormatPromptPath(string cwd, string fullPath)
    {
        if (!string.IsNullOrWhiteSpace(cwd))
        {
            try
            {
                return Path.GetRelativePath(cwd, fullPath).Replace('\\', '/');
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return fullPath.Replace('\\', '/');
    }

    private static string? FindFirst(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static string? FindOptional(string? dir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return null;
        }

        var candidate = Path.Combine(dir, fileName);
        return File.Exists(candidate) ? candidate : null;
    }

    private static string? TryReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TryGetFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ containment dedupe

    /// <summary>
    /// Drops an earlier instruction file when a later (closer/more authoritative) file contains all
    /// of its non-empty lines as a contiguous run, mirroring omp's paragraph containment dedupe.
    /// </summary>
    private static List<(string FullPath, string DisplayPath, string Content)> DedupeContained(
        List<(string FullPath, string DisplayPath, string Content)> files)
    {
        if (files.Count < 2)
        {
            return files;
        }

        var lines = files.Select(file => NormalizeLines(file.Content)).ToList();
        var keep = new List<(string FullPath, string DisplayPath, string Content)>(files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            var contained = false;
            if (lines[i].Length > 0)
            {
                for (var j = i + 1; j < files.Count; j++)
                {
                    if (ContainsRun(lines[j], lines[i]))
                    {
                        contained = true;
                        break;
                    }
                }
            }

            if (!contained)
            {
                keep.Add(files[i]);
            }
        }

        return keep;
    }

    private static string[] NormalizeLines(string content)
    {
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var result = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                result.Add(trimmed);
            }
        }

        return result.ToArray();
    }

    private static bool ContainsRun(string[] haystack, string[] needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length)
        {
            return false;
        }

        for (var start = 0; start <= haystack.Length - needle.Length; start++)
        {
            var match = true;
            for (var i = 0; i < needle.Length; i++)
            {
                if (!string.Equals(haystack[start + i], needle[i], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    // ------------------------------------------------------------------ @path imports

    /// <summary>
    /// Expands Claude-Code-style <c>@path</c> imports inside an instruction file: <c>@</c> at line
    /// start or after whitespace, relative to the importing file's directory, <c>~/</c> for home,
    /// <c>\ </c> for a literal space, skipped inside fenced or inline code, bounded depth 5 / 256 reads.
    /// </summary>
    public static string ExpandAtImports(string content, string sourceFile, string? home)
    {
        ArgumentNullException.ThrowIfNull(content);
        var remaining = MaxAtImportExpansions;
        var chain = new HashSet<string>(PathComparer) { TryGetFullPath(sourceFile) ?? sourceFile };
        return ExpandAtImportsCore(content, sourceFile, home, MaxAtImportDepth, chain, ref remaining);
    }

    private static string ExpandAtImportsCore(
        string content,
        string sourceFile,
        string? home,
        int depth,
        HashSet<string> chain,
        ref int remaining)
    {
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var builder = new StringBuilder(content.Length);
        var inFence = false;
        char fenceChar = '\0';
        var fenceLength = 0;
        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex];
            if (IsFenceLine(line, out var marker, out var markerLength, out var hasInfo))
            {
                if (!inFence)
                {
                    inFence = true;
                    fenceChar = marker;
                    fenceLength = markerLength;
                }
                else if (marker == fenceChar && markerLength >= fenceLength && !hasInfo)
                {
                    inFence = false;
                }

                builder.Append(line);
                if (lineIndex < lines.Length - 1)
                {
                    builder.Append('\n');
                }

                continue;
            }

            if (inFence || !line.Contains('@', StringComparison.Ordinal))
            {
                builder.Append(line);
                if (lineIndex < lines.Length - 1)
                {
                    builder.Append('\n');
                }

                continue;
            }

            builder.Append(ExpandAtImportsInLine(line, sourceFile, home, depth, chain, ref remaining));
            if (lineIndex < lines.Length - 1)
            {
                builder.Append('\n');
            }
        }

        return builder.ToString();
    }

    private static string ExpandAtImportsInLine(
        string line,
        string sourceFile,
        string? home,
        int depth,
        HashSet<string> chain,
        ref int remaining)
    {
        var output = new StringBuilder(line.Length);
        var i = 0;
        var inInlineCode = false;
        while (i < line.Length)
        {
            var c = line[i];
            if (c == '`')
            {
                inInlineCode = !inInlineCode;
                output.Append(c);
                i++;
                continue;
            }

            if (!inInlineCode &&
                c == '@' &&
                (i == 0 || line[i - 1] is ' ' or '\t') &&
                i + 1 < line.Length &&
                IsImportStart(line[i + 1]))
            {
                var tokenStart = i + 1;
                var end = tokenStart;
                while (end < line.Length)
                {
                    if (line[end] == '\\' && end + 1 < line.Length && line[end + 1] == ' ')
                    {
                        end += 2;
                        continue;
                    }

                    if (char.IsWhiteSpace(line[end]))
                    {
                        break;
                    }

                    end++;
                }

                var token = line[tokenStart..end];
                var trimmedToken = token.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '"', '\'');
                var trailing = token[trimmedToken.Length..];
                var resolved = ResolveImportPath(trimmedToken, sourceFile, home);
                if (resolved is not null &&
                    remaining > 0 &&
                    depth > 0 &&
                    !chain.Contains(resolved) &&
                    TryReadText(resolved) is { } imported)
                {
                    remaining--;
                    chain.Add(resolved);
                    string expanded;
                    try
                    {
                        expanded = depth > 1
                            ? ExpandAtImportsCore(imported, resolved, home, depth - 1, chain, ref remaining)
                            : imported;
                    }
                    finally
                    {
                        chain.Remove(resolved);
                    }

                    output.Append(expanded.Trim());
                    output.Append(trailing);
                }
                else
                {
                    output.Append('@');
                    output.Append(token);
                }

                i = end;
                continue;
            }

            output.Append(c);
            i++;
        }

        return output.ToString();
    }

    private static bool IsImportStart(char c) =>
        c is '.' or '/' or '~' or '_' or '-' || char.IsLetterOrDigit(c);

    private static string? ResolveImportPath(string token, string sourceFile, string? home)
    {
        if (token.Length == 0)
        {
            return null;
        }

        var unescaped = token.Replace("\\ ", " ", StringComparison.Ordinal);
        string candidate;
        if (unescaped == "~" || unescaped.StartsWith("~/", StringComparison.Ordinal) || unescaped.StartsWith("~\\", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(home))
            {
                return null;
            }

            candidate = unescaped.Length == 1 ? home : Path.Combine(home, unescaped[2..]);
        }
        else if (Path.IsPathRooted(unescaped))
        {
            candidate = unescaped;
        }
        else
        {
            var baseDir = TryGetFullPath(sourceFile) is { } full ? Path.GetDirectoryName(full) : null;
            if (string.IsNullOrEmpty(baseDir))
            {
                return null;
            }

            candidate = Path.Combine(baseDir, unescaped);
        }

        return TryGetFullPath(candidate);
    }

    private static bool IsFenceLine(string line, out char marker, out int length, out bool hasInfo)
    {
        marker = '\0';
        length = 0;
        hasInfo = false;
        var i = 0;
        while (i < line.Length && i < 4 && line[i] == ' ')
        {
            i++;
        }

        if (i >= line.Length || line[i] is not ('`' or '~'))
        {
            return false;
        }

        var ch = line[i];
        var start = i;
        while (i < line.Length && line[i] == ch)
        {
            i++;
        }

        length = i - start;
        if (length < 3)
        {
            return false;
        }

        marker = ch;
        // A closing fence carries only the marker run; an opening fence may carry an info string.
        hasInfo = line[i..].Trim().Length > 0;
        return true;
    }

    // ------------------------------------------------------------------ instructions globs

    private static string ExpandHomeInPattern(string pattern, string? home)
    {
        if (pattern != "~" &&
            !pattern.StartsWith("~/", StringComparison.Ordinal) &&
            !pattern.StartsWith("~\\", StringComparison.Ordinal))
        {
            return pattern;
        }

        if (string.IsNullOrWhiteSpace(home))
        {
            return pattern;
        }

        return pattern.Length == 1 ? home! : Path.Combine(home!, pattern[2..]);
    }

    private static IEnumerable<string> ExpandInstructionPattern(string pattern, string cwd, string? home)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            yield break;
        }

        pattern = ExpandHomeInPattern(pattern, home);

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
        var ignoreCase = OperatingSystem.IsWindows();

        var matches = new List<string>();
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(
                baseDirectory,
                "*",
                new EnumerationOptions
                {
                    RecurseSubdirectories = recursive,
                    IgnoreInaccessible = true,
                    AttributesToSkip = 0,
                    ReturnSpecialDirectories = false,
                });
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
                if (PermissionEngine.GlobMatch(suffixPattern, relative, ignoreCase))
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
        List<string> files;
        try
        {
            files = new List<string>(Directory.EnumerateFiles(
                directory,
                "*",
                new EnumerationOptions
                {
                    RecurseSubdirectories = !topOnly,
                    IgnoreInaccessible = true,
                    AttributesToSkip = 0,
                    ReturnSpecialDirectories = false,
                }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        files.Sort(StringComparer.Ordinal);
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
}
