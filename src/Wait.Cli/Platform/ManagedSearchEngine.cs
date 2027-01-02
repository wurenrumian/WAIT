using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Text;
using System.Text.RegularExpressions;

namespace Wait.Cli.Platform;

/// <summary>
/// Managed glob/grep engine over a directory tree. Excludes build/VCS directories, honors a
/// simple root .gitignore, skips binary and very large files in grep, and returns deterministic
/// sorted results. Grep streams files line-by-line through pooled buffers (no whole-file reads).
/// </summary>
public sealed class ManagedSearchEngine : ISearchEngine
{
    private const long MaxGrepFileBytes = 5 * 1024 * 1024;
    private const int BinaryProbeBytes = 8192;
    private const int GrepByteChunk = 32 * 1024;
    private const int GrepCharChunk = 64 * 1024;

    private static readonly Encoding Utf8 = Encoding.UTF8;
    private static readonly Encoding Utf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
    private static readonly Encoding Utf16Be = new UnicodeEncoding(bigEndian: true, byteOrderMark: false);
    private static readonly Encoding Utf32Le = new UTF32Encoding(bigEndian: false, byteOrderMark: false);
    private static readonly Encoding Utf32Be = new UTF32Encoding(bigEndian: true, byteOrderMark: false);

    private static readonly string[] ExcludedDirectoryNames =
    [
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        "out",
    ];

    private static readonly ConcurrentDictionary<string, GitIgnoreCacheEntry> GitIgnoreCache =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public IReadOnlyList<string> Glob(
        string root,
        string pattern,
        int maxResults = 300,
        bool includeHidden = false,
        CancellationToken ct = default) =>
        GlobFiltered(root, pattern, maxResults, includeHidden, entryFilter: null, ct);

    internal static IReadOnlyList<string> GlobFiltered(
        string root,
        string pattern,
        int maxResults,
        bool includeHidden,
        Func<string, bool, bool>? entryFilter,
        CancellationToken ct = default)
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
        var matches = new List<string>();
        foreach (var (fullPath, relativePath, isDirectory) in EnumerateEntriesOrdered(
                     rootFull,
                     includeDirectories: true,
                     includeHidden,
                     ignoreRules,
                     entryFilter,
                     ct))
        {
            if (matches.Count >= maxResults)
            {
                break;
            }

            if (ignoreRules.Length > 0 && IsIgnored(ignoreRules, relativePath))
            {
                continue;
            }

            if (entryFilter is not null && !entryFilter(fullPath, isDirectory))
            {
                continue;
            }

            if (matcher.IsMatch(relativePath))
            {
                matches.Add(relativePath);
            }
        }

        // The ordered enumerator yields relative paths in ordinal order, so matches stay sorted
        // and small limits do not pay for sorting the whole tree.
        return matches;
    }

    public IReadOnlyList<GrepMatch> Grep(
        string root,
        string pattern,
        string? globFilter,
        bool isRegex,
        bool caseSensitive,
        int contextLines,
        int maxResults = 300,
        CancellationToken ct = default) =>
        GrepFiltered(root, pattern, globFilter, isRegex, caseSensitive, contextLines, maxResults, entryFilter: null, ct);

    internal static IReadOnlyList<GrepMatch> GrepFiltered(
        string root,
        string pattern,
        string? globFilter,
        bool isRegex,
        bool caseSensitive,
        int contextLines,
        int maxResults,
        Func<string, bool, bool>? entryFilter,
        CancellationToken ct = default)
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
        var results = new List<GrepMatch>();

        foreach (var (fullPath, relativePath, _) in EnumerateEntriesOrdered(
                     rootFull,
                     includeDirectories: false,
                     includeHidden: true,
                     ignoreRules,
                     entryFilter,
                     ct))
        {
            ct.ThrowIfCancellationRequested();
            if (results.Count >= maxResults)
            {
                break;
            }

            if (ignoreRules.Length > 0 && IsIgnored(ignoreRules, relativePath))
            {
                continue;
            }

            if (filter is not null && !filter.IsMatch(relativePath))
            {
                continue;
            }

            if (entryFilter is not null && !entryFilter(fullPath, false))
            {
                continue;
            }

            GrepFile(fullPath, relativePath, matcher, contextLines, maxResults, results, strictSingleFile: false, ct);
        }

        return results;
    }

    /// <summary>
    /// Streams an explicitly requested single file without applying the directory-scan 5 MiB cap;
    /// unreadable files or binary files (NUL byte without Unicode BOM) raise <see cref="IOException"/>
    /// instead of silently reporting no matches.
    /// </summary>
    public static IReadOnlyList<GrepMatch> GrepSingleFile(
        string fullPath,
        string displayPath,
        string pattern,
        bool isRegex,
        bool caseSensitive,
        int contextLines,
        int maxResults = 300,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrEmpty(pattern) || maxResults <= 0)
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
        var results = new List<GrepMatch>();
        GrepFile(fullPath, displayPath, matcher, contextLines, maxResults, results, strictSingleFile: true, ct);
        return results;
    }

    private static void GrepFile(
        string fullPath,
        string relativePath,
        Regex matcher,
        int contextLines,
        int maxResults,
        List<GrepMatch> results,
        bool strictSingleFile,
        CancellationToken ct)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);
        }
        catch (Exception ex) when (!strictSingleFile && ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        catch when (!strictSingleFile)
        {
            return;
        }

        using (stream)
        {
            long length;
            try
            {
                length = stream.Length;
            }
            catch when (!strictSingleFile)
            {
                return;
            }

            if (length == 0 || (!strictSingleFile && length > MaxGrepFileBytes))
            {
                return;
            }

            var probe = ArrayPool<byte>.Shared.Rent(BinaryProbeBytes);
            (Encoding Encoding, int Offset, bool IsUnicodeBom) detected;
            try
            {
                var probeLength = ReadFully(stream, probe, Math.Min(BinaryProbeBytes, (int)Math.Min(length, BinaryProbeBytes)));
                if (probeLength == 0)
                {
                    return;
                }

                detected = DetectEncoding(probe.AsSpan(0, probeLength));
                if (!detected.IsUnicodeBom)
                {
                    for (var i = 0; i < probeLength; i++)
                    {
                        if (probe[i] == 0)
                        {
                            if (strictSingleFile)
                            {
                                throw new IOException($"Binary file (NUL byte detected): {relativePath} cannot be searched as text.");
                            }

                            return;
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(probe);
            }

            try
            {
                stream.Position = detected.Offset;
            }
            catch when (!strictSingleFile)
            {
                return;
            }

            var byteBuffer = ArrayPool<byte>.Shared.Rent(GrepByteChunk);
            var charBuffer = ArrayPool<char>.Shared.Rent(GrepCharChunk);
            var lineBuffer = ArrayPool<char>.Shared.Rent(256);
            try
            {
                var decoder = detected.Encoding.GetDecoder();
                var lineNumber = 0;
                var lineLength = 0;
                var lastEmitted = 0;
                var pendingAfter = 0;
                Queue<(int Number, string Text)>? context =
                    contextLines > 0 ? new Queue<(int, string)>(contextLines + 1) : null;

                void Emit(int number, string text)
                {
                    if (results.Count >= maxResults || number <= lastEmitted)
                    {
                        return;
                    }

                    results.Add(new GrepMatch(relativePath, number, text));
                    lastEmitted = number;
                }

                void ProcessLine(ReadOnlySpan<char> line)
                {
                    if (line.Length > 0 && line[^1] == '\r')
                    {
                        line = line[..^1];
                    }

                    lineNumber++;
                    if (pendingAfter > 0)
                    {
                        if (lineNumber > lastEmitted)
                        {
                            Emit(lineNumber, line.ToString());
                        }

                        pendingAfter--;
                    }

                    if (matcher.IsMatch(line))
                    {
                        if (context is { Count: > 0 })
                        {
                            foreach (var (number, text) in context)
                            {
                                Emit(number, text);
                            }

                            context.Clear();
                        }

                        if (lineNumber > lastEmitted)
                        {
                            Emit(lineNumber, line.ToString());
                        }

                        pendingAfter = contextLines;
                    }
                    else if (context is not null)
                    {
                        if (context.Count == contextLines)
                        {
                            context.Dequeue();
                        }

                        context.Enqueue((lineNumber, line.ToString()));
                    }
                }

                bool AppendDecoded(char[] chars, int count)
                {
                    for (var i = 0; i < count; i++)
                    {
                        var c = chars[i];
                        if (c == '\n')
                        {
                            ProcessLine(lineBuffer.AsSpan(0, lineLength));
                            lineLength = 0;
                            if (results.Count >= maxResults)
                            {
                                return true;
                            }
                        }
                        else
                        {
                            if (lineLength == lineBuffer.Length)
                            {
                                var grown = ArrayPool<char>.Shared.Rent(lineBuffer.Length * 2);
                                lineBuffer.AsSpan(0, lineLength).CopyTo(grown);
                                ArrayPool<char>.Shared.Return(lineBuffer);
                                lineBuffer = grown;
                            }

                            lineBuffer[lineLength++] = c;
                        }
                    }

                    return false;
                }

                var bytesRead = 0;
                while ((bytesRead = stream.Read(byteBuffer, 0, byteBuffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var offset = 0;
                    while (offset < bytesRead)
                    {
                        decoder.Convert(
                            byteBuffer,
                            offset,
                            bytesRead - offset,
                            charBuffer,
                            0,
                            charBuffer.Length,
                            flush: false,
                            out var bytesUsed,
                            out var charsUsed,
                            out _);
                        offset += bytesUsed;
                        if (charsUsed > 0 && AppendDecoded(charBuffer, charsUsed))
                        {
                            return;
                        }

                        if (bytesUsed == 0 && charsUsed == 0)
                        {
                            break;
                        }
                    }
                }

                decoder.Convert(
                    byteBuffer,
                    0,
                    0,
                    charBuffer,
                    0,
                    charBuffer.Length,
                    flush: true,
                    out _,
                    out var finalChars,
                    out _);
                if (finalChars > 0 && AppendDecoded(charBuffer, finalChars))
                {
                    return;
                }

                if (lineLength > 0)
                {
                    ProcessLine(lineBuffer.AsSpan(0, lineLength));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(byteBuffer);
                ArrayPool<char>.Shared.Return(charBuffer);
                ArrayPool<char>.Shared.Return(lineBuffer);
            }
        }
    }

    private static int ReadFully(FileStream stream, byte[] buffer, int count)
    {
        var total = 0;
        while (total < count)
        {
            var read = stream.Read(buffer, total, count - total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static (Encoding Encoding, int Offset, bool IsUnicodeBom) DetectEncoding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            return (Utf32Le, 4, true);
        }

        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            return (Utf32Be, 4, true);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (Utf16Le, 2, true);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (Utf16Be, 2, true);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (Utf8, 3, false);
        }

        return (Utf8, 0, false);
    }

    private static bool IsHiddenEntry(ReadOnlySpan<char> name, FileAttributes attributes)
    {
        return (name.Length > 0 && name[0] == '.') || (attributes & FileAttributes.Hidden) != 0;
    }

    private static bool IsExcludedDirectory(ReadOnlySpan<char> name)
    {
        foreach (var excluded in ExcludedDirectoryNames)
        {
            if (name.Equals(excluded, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Lazily yields entries in the same ordinal relative-path order as sorting the whole tree,
    /// using a min-heap over pending entries and expanding directories only as they are popped.
    /// Small max-result requests therefore stop early instead of materializing/sorting every
    /// entry under the root; excluded/hidden/ignored directories are still pruned identically.
    /// </summary>
    private static IEnumerable<(string FullPath, string RelativePath, bool IsDirectory)> EnumerateEntriesOrdered(
        string rootFull,
        bool includeDirectories,
        bool includeHidden,
        IgnoreRule[] ignoreRules,
        Func<string, bool, bool>? entryFilter,
        CancellationToken ct)
    {
        var pruneIgnoredDirectories = ignoreRules.Length > 0 && !HasNegatedRule(ignoreRules);
        var queue = new PriorityQueue<(string FullPath, string RelativePath, bool IsDirectory), string>(
            StringComparer.Ordinal);

        void EnqueueDirectory(string directory)
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
                ReturnSpecialDirectories = false,
                MatchType = MatchType.Simple,
            };
            var entries = new FileSystemEnumerable<(string FullPath, string RelativePath, bool IsDirectory)>(
                directory,
                (ref FileSystemEntry entry) =>
                {
                    var full = entry.ToFullPath();
                    return (full, RelativePath(rootFull, full), entry.IsDirectory);
                },
                options)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        return false;
                    }

                    return includeHidden || !IsHiddenEntry(entry.FileName, entry.Attributes);
                },
            };

            foreach (var (full, relative, isDirectory) in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (isDirectory)
                {
                    if (entryFilter is not null && !entryFilter(full, true))
                    {
                        continue;
                    }

                    var fileName = Path.GetFileName(full);
                    var canRecurse = !IsExcludedDirectory(fileName) &&
                                     !(pruneIgnoredDirectories && IsIgnored(ignoreRules, relative));
                    if (includeDirectories || canRecurse)
                    {
                        queue.Enqueue((full, relative, true), relative);
                    }
                }
                else
                {
                    queue.Enqueue((full, relative, false), relative);
                }
            }
        }

        EnqueueDirectory(rootFull);
        while (queue.TryDequeue(out var entry, out _))
        {
            ct.ThrowIfCancellationRequested();
            if (entry.IsDirectory)
            {
                if (includeDirectories)
                {
                    yield return (entry.FullPath, entry.RelativePath, true);
                }

                var fileName = Path.GetFileName(entry.FullPath);
                var canRecurse = !IsExcludedDirectory(fileName) &&
                                 !(pruneIgnoredDirectories && IsIgnored(ignoreRules, entry.RelativePath));
                if (canRecurse)
                {
                    EnqueueDirectory(entry.FullPath);
                }

                continue;
            }

            yield return (entry.FullPath, entry.RelativePath, false);
        }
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
                    AppendEscapedLiteral(sb, c);
                    break;
            }
        }

        return sb.ToString();
    }

    private static void AppendEscapedLiteral(StringBuilder sb, char c)
    {
        switch (c)
        {
            case '\\':
            case '.':
            case '+':
            case '(':
            case ')':
            case '[':
            case ']':
            case '^':
            case '$':
            case '|':
            case '#':
                sb.Append('\\').Append(c);
                break;
            default:
                sb.Append(c);
                break;
        }
    }

    private static IgnoreRule[] LoadGitIgnore(string rootFull)
    {
        var path = Path.Combine(rootFull, ".gitignore");
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return Array.Empty<IgnoreRule>();
            }

            var stamp = info.LastWriteTimeUtc;
            var length = info.Length;
            if (GitIgnoreCache.TryGetValue(path, out var cached) &&
                cached.LastWriteUtc == stamp &&
                cached.Length == length)
            {
                return cached.Rules;
            }

            var rules = ParseGitIgnore(path);
            if (GitIgnoreCache.Count > 128)
            {
                GitIgnoreCache.Clear();
            }

            GitIgnoreCache[path] = new GitIgnoreCacheEntry(stamp, length, rules);
            return rules;
        }
        catch
        {
            return Array.Empty<IgnoreRule>();
        }
    }

    private static IgnoreRule[] ParseGitIgnore(string path)
    {
        var rules = new List<IgnoreRule>();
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
            return rules.ToArray();
        }

        return rules.ToArray();
    }

    private static bool HasNegatedRule(IgnoreRule[] rules)
    {
        foreach (var rule in rules)
        {
            if (rule.Negated)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsIgnored(IgnoreRule[] rules, string relativePath)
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

    private sealed record GitIgnoreCacheEntry(DateTime LastWriteUtc, long Length, IgnoreRule[] Rules);
}
