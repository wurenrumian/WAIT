using System.Text;
using System.Text.RegularExpressions;

namespace Wait.Cli.Platform.Windows;

/// <summary>
/// Managed glob/grep engine over a directory tree. Excludes build/VCS directories, honors a
/// simple root .gitignore, skips binary and very large files in grep, and returns deterministic
/// sorted results.
/// </summary>
public sealed class ManagedSearchEngine : ISearchEngine
{
    private const long MaxGrepFileBytes = 5 * 1024 * 1024;
    private const int BinaryProbeBytes = 8192;

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        "out",
    };

    public IReadOnlyList<string> Glob(string root, string pattern, int maxResults = 300, bool includeHidden = false)
    {
        if (string.IsNullOrWhiteSpace(root) ||
            string.IsNullOrEmpty(pattern) ||
            maxResults <= 0 ||
            !Directory.Exists(root))
        {
            return Array.Empty<string>();
        }

        var normalizedPattern = pattern.Replace('\\', '/');
        if (normalizedPattern.StartsWith("./", StringComparison.Ordinal))
        {
            normalizedPattern = normalizedPattern[2..];
        }

        Regex matcher;
        try
        {
            matcher = CompileGlob(normalizedPattern);
        }
        catch (ArgumentException)
        {
            return Array.Empty<string>();
        }

        var rootFull = Path.GetFullPath(root);
        var ignoreRules = LoadGitIgnore(rootFull);
        var entries = EnumerateEntries(rootFull, includeDirectories: true, includeHidden);
        var matches = new List<string>();
        foreach (var (_, relativePath) in entries)
        {
            if (IsIgnored(ignoreRules, relativePath))
            {
                continue;
            }

            if (matcher.IsMatch(relativePath))
            {
                matches.Add(relativePath);
            }
        }

        matches.Sort(StringComparer.Ordinal);
        if (matches.Count > maxResults)
        {
            matches.RemoveRange(maxResults, matches.Count - maxResults);
        }

        return matches;
    }

    public IReadOnlyList<GrepMatch> Grep(
        string root,
        string pattern,
        string? globFilter,
        bool isRegex,
        bool caseSensitive,
        int contextLines,
        int maxResults = 300)
    {
        if (string.IsNullOrWhiteSpace(root) ||
            string.IsNullOrEmpty(pattern) ||
            maxResults <= 0 ||
            !Directory.Exists(root))
        {
            return Array.Empty<GrepMatch>();
        }

        if (contextLines < 0)
        {
            contextLines = 0;
        }

        var regexPattern = isRegex ? pattern : Regex.Escape(pattern);
        var options = RegexOptions.CultureInvariant |
                      (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
        var matcher = new Regex(regexPattern, options, TimeSpan.FromSeconds(2));

        Regex? filter = null;
        if (!string.IsNullOrWhiteSpace(globFilter))
        {
            var normalizedFilter = globFilter.Replace('\\', '/').Trim();
            if (normalizedFilter.StartsWith("./", StringComparison.Ordinal))
            {
                normalizedFilter = normalizedFilter[2..];
            }

            filter = CompileGlob(normalizedFilter);
        }

        var rootFull = Path.GetFullPath(root);
        var ignoreRules = LoadGitIgnore(rootFull);
        var files = EnumerateEntries(rootFull, includeDirectories: false, includeHidden: true);
        var results = new List<GrepMatch>();

        foreach (var (fullPath, relativePath) in files)
        {
            if (results.Count >= maxResults)
            {
                break;
            }

            if (IsIgnored(ignoreRules, relativePath))
            {
                continue;
            }

            if (filter is not null && !filter.IsMatch(relativePath))
            {
                continue;
            }

            bool tooLarge;
            try
            {
                tooLarge = new FileInfo(fullPath).Length > MaxGrepFileBytes;
            }
            catch
            {
                continue;
            }

            if (tooLarge)
            {
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(fullPath);
            }
            catch
            {
                continue;
            }

            if (bytes.Length == 0)
            {
                continue;
            }

            var (encoding, offset, isUnicodeBom) = DetectEncoding(bytes);
            if (!isUnicodeBom)
            {
                var probeLength = Math.Min(bytes.Length, BinaryProbeBytes);
                var binary = false;
                for (var i = 0; i < probeLength; i++)
                {
                    if (bytes[i] == 0)
                    {
                        binary = true;
                        break;
                    }
                }

                if (binary)
                {
                    continue;
                }
            }

            var text = encoding.GetString(bytes, offset, bytes.Length - offset);
            var rawLines = text.Split('\n');
            var lineCount = rawLines.Length;
            if (lineCount > 0 && rawLines[^1].Length == 0)
            {
                lineCount--;
            }

            var lastEmittedLine = 0;
            for (var i = 0; i < lineCount && results.Count < maxResults; i++)
            {
                var line = TrimCarriageReturn(rawLines[i]);
                if (!matcher.IsMatch(line))
                {
                    continue;
                }

                var start = Math.Max(0, i - contextLines);
                var end = Math.Min(lineCount - 1, i + contextLines);
                for (var k = start; k <= end && results.Count < maxResults; k++)
                {
                    var lineNumber = k + 1;
                    if (lineNumber <= lastEmittedLine)
                    {
                        continue;
                    }

                    results.Add(new GrepMatch(relativePath, lineNumber, TrimCarriageReturn(rawLines[k])));
                    lastEmittedLine = lineNumber;
                }
            }
        }

        return results;
    }

    private static (Encoding Encoding, int Offset, bool IsUnicodeBom) DetectEncoding(byte[] bytes)
    {
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            return (new UTF32Encoding(bigEndian: false, byteOrderMark: false), 4, true);
        }

        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            return (new UTF32Encoding(bigEndian: true, byteOrderMark: false), 4, true);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: false), 2, true);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (new UnicodeEncoding(bigEndian: true, byteOrderMark: false), 2, true);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (Encoding.UTF8, 3, false);
        }

        return (Encoding.UTF8, 0, false);
    }

    private static string TrimCarriageReturn(string line)
    {
        return line.Length > 0 && line[^1] == '\r' ? line[..^1] : line;
    }

    private static bool IsHiddenEntry(string name, FileAttributes attributes)
    {
        return name.StartsWith('.') || (attributes & FileAttributes.Hidden) != 0;
    }

    private static List<(string FullPath, string RelativePath)> EnumerateEntries(
        string rootFull,
        bool includeDirectories,
        bool includeHidden)
    {
        var results = new List<(string, string)>();
        var stack = new Stack<string>();
        stack.Push(rootFull);

        while (stack.Count > 0)
        {
            var directory = stack.Pop();
            List<string> entries;
            try
            {
                entries = new List<string>(Directory.EnumerateFileSystemEntries(directory));
            }
            catch
            {
                continue;
            }

            foreach (var entry in entries)
            {
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch
                {
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var name = Path.GetFileName(entry);
                if (!includeHidden && IsHiddenEntry(name, attributes))
                {
                    continue;
                }

                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (isDirectory)
                {
                    if (ExcludedDirectories.Contains(name))
                    {
                        continue;
                    }

                    if (includeDirectories)
                    {
                        results.Add((entry, RelativePath(rootFull, entry)));
                    }

                    stack.Push(entry);
                }
                else
                {
                    results.Add((entry, RelativePath(rootFull, entry)));
                }
            }
        }

        results.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Item2, b.Item2));
        return results;
    }

    private static string RelativePath(string rootFull, string fullPath)
    {
        return Path.GetRelativePath(rootFull, fullPath).Replace('\\', '/');
    }

    private static Regex CompileGlob(string pattern)
    {
        var hasSlash = pattern.Contains('/');
        var body = TranslateGlob(pattern);
        var regex = hasSlash ? "^" + body + "$" : "^(?:.*/)?" + body + "$";
        var options = RegexOptions.CultureInvariant |
                      (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);
        return new Regex(regex, options, TimeSpan.FromSeconds(2));
    }

    private static string TranslateGlob(string pattern)
    {
        var sb = new StringBuilder(pattern.Length * 2);
        var braceDepth = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            switch (c)
            {
                case '*':
                    if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                    {
                        while (i + 1 < pattern.Length && pattern[i + 1] == '*')
                        {
                            i++;
                        }

                        if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                        {
                            i++;
                            sb.Append("(?:.*/)?");
                        }
                        else
                        {
                            sb.Append(".*");
                        }
                    }
                    else
                    {
                        sb.Append("[^/]*");
                    }

                    break;
                case '?':
                    sb.Append("[^/]");
                    break;
                case '{':
                    braceDepth++;
                    sb.Append("(?:");
                    break;
                case '}':
                    if (braceDepth > 0)
                    {
                        braceDepth--;
                        sb.Append(')');
                    }
                    else
                    {
                        sb.Append("\\}");
                    }

                    break;
                case ',':
                    sb.Append(braceDepth > 0 ? "|" : ",");
                    break;
                default:
                    sb.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }

        return sb.ToString();
    }

    private static List<IgnoreRule> LoadGitIgnore(string rootFull)
    {
        var rules = new List<IgnoreRule>();
        var path = Path.Combine(rootFull, ".gitignore");
        if (!File.Exists(path))
        {
            return rules;
        }

        try
        {
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                var negated = line[0] == '!';
                if (negated)
                {
                    line = line[1..].Trim();
                }

                if (line.Length == 0)
                {
                    continue;
                }

                var dirOnly = line.EndsWith('/');
                line = line.TrimEnd('/');
                line = line.TrimStart('/');
                if (line.Length == 0)
                {
                    continue;
                }

                line = line.Replace('\\', '/');
                var hasSlash = line.Contains('/');
                var body = TranslateGlob(line);
                string regexText;
                if (hasSlash)
                {
                    regexText = "^" + body + (dirOnly ? "(?:/.*)?$" : "$");
                }
                else
                {
                    regexText = "^(?:.*/)?" + body + (dirOnly ? "(?:/.*)?$" : "$");
                }

                try
                {
                    var options = RegexOptions.CultureInvariant |
                                  (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);
                    rules.Add(new IgnoreRule(new Regex(regexText, options, TimeSpan.FromSeconds(1)), negated));
                }
                catch (ArgumentException)
                {
                    // Ignore unsupported pattern forms.
                }
            }
        }
        catch
        {
            return rules;
        }

        return rules;
    }

    private static bool IsIgnored(List<IgnoreRule> rules, string relativePath)
    {
        var ignored = false;
        foreach (var rule in rules)
        {
            if (rule.Pattern.IsMatch(relativePath))
            {
                ignored = !rule.Negated;
            }
        }

        return ignored;
    }

    private sealed record IgnoreRule(Regex Pattern, bool Negated);
}
