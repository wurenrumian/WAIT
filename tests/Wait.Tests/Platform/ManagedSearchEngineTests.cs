using System.Text;
using Wait.Cli.Platform.Windows;
using Xunit;

namespace Wait.Tests.Platform;

public sealed class ManagedSearchEngineTests
{
    private static void WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(false));
    }

    private static void WriteBytes(string root, string relativePath, byte[] content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
    }

    private static TempDirectory CreateTree()
    {
        var temp = new TempDirectory("w8-search-");
        WriteFile(temp.Root, "src/a.cs", "Alpha\nbeta\ngamma\nALPHA\nbeta2\n");
        WriteFile(temp.Root, "src/readme.md", "readme\n");
        WriteFile(temp.Root, "src/deep/b.cs", "class B {}\n");
        WriteFile(temp.Root, "tests/b.txt", "alpha beta\n");
        WriteFile(temp.Root, "tests/t.cs", "Alpha test\n");
        WriteFile(temp.Root, "node_modules/pkg/x.cs", "Alpha\n");
        WriteFile(temp.Root, "bin/x.cs", "Alpha\n");
        WriteFile(temp.Root, "obj/x.cs", "Alpha\n");
        WriteFile(temp.Root, ".git/config", "Alpha\n");
        WriteFile(temp.Root, ".vs/x.cs", "Alpha\n");
        WriteFile(temp.Root, "out/x.cs", "Alpha\n");
        return temp;
    }

    [Fact]
    public void Glob_ExcludesBuildAndVcsDirectories_AndIsDeterministic()
    {
        using var temp = CreateTree();
        var engine = new ManagedSearchEngine();

        var matches = engine.Glob(temp.Root, "*.cs");

        Assert.Equal(new[] { "src/a.cs", "src/deep/b.cs", "tests/t.cs" }, matches);
    }

    [Fact]
    public void Glob_SupportsDoubleStarBracesAndMaxResults()
    {
        using var temp = CreateTree();
        var engine = new ManagedSearchEngine();

        Assert.Equal(new[] { "src/a.cs", "src/deep/b.cs" }, engine.Glob(temp.Root, "src/**/*.cs"));
        Assert.Equal(new[] { "src/a.cs", "src/readme.md" }, engine.Glob(temp.Root, "src/*.{cs,md}"));
        Assert.Equal(new[] { "src/a.cs", "src/deep/b.cs", "tests/t.cs" }, engine.Glob(temp.Root, "**/*.cs"));
        Assert.Single(engine.Glob(temp.Root, "*.cs", maxResults: 1));
        Assert.Empty(engine.Glob(temp.Root, "*.nomatch"));
        Assert.Empty(engine.Glob(temp.Combine("does-not-exist"), "*.cs"));
        Assert.Contains("src/deep", engine.Glob(temp.Root, "src/**"));
    }

    [Fact]
    public void Grep_LiteralCaseSensitiveAndInsensitive()
    {
        using var temp = CreateTree();
        var engine = new ManagedSearchEngine();

        var sensitive = engine.Grep(temp.Root, "Alpha", null, isRegex: false, caseSensitive: true, contextLines: 0);
        Assert.Equal(new[] { ("src/a.cs", 1, "Alpha"), ("tests/t.cs", 1, "Alpha test") }, sensitive.Select(m => (m.Path, m.LineNumber, m.Line)));

        var insensitive = engine.Grep(temp.Root, "alpha", null, isRegex: false, caseSensitive: false, contextLines: 0);
        Assert.Equal(
            new[] { ("src/a.cs", 1, "Alpha"), ("src/a.cs", 4, "ALPHA"), ("tests/b.txt", 1, "alpha beta"), ("tests/t.cs", 1, "Alpha test") },
            insensitive.Select(m => (m.Path, m.LineNumber, m.Line)));
    }

    [Fact]
    public void Grep_RegexContextIncludeAndLimit()
    {
        using var temp = CreateTree();
        var engine = new ManagedSearchEngine();

        var regex = engine.Grep(temp.Root, "^beta\\d*$", null, isRegex: true, caseSensitive: true, contextLines: 0);
        Assert.Equal(new[] { ("src/a.cs", 2, "beta"), ("src/a.cs", 5, "beta2") }, regex.Select(m => (m.Path, m.LineNumber, m.Line)));

        var withContext = engine.Grep(temp.Root, "gamma", null, isRegex: false, caseSensitive: true, contextLines: 1);
        Assert.Equal(
            new[] { ("src/a.cs", 2, "beta"), ("src/a.cs", 3, "gamma"), ("src/a.cs", 4, "ALPHA") },
            withContext.Select(m => (m.Path, m.LineNumber, m.Line)));

        var filtered = engine.Grep(temp.Root, "alpha", "*.txt", isRegex: false, caseSensitive: false, contextLines: 0);
        Assert.Equal(new[] { ("tests/b.txt", 1, "alpha beta") }, filtered.Select(m => (m.Path, m.LineNumber, m.Line)));

        var limited = engine.Grep(temp.Root, "Alpha", null, isRegex: false, caseSensitive: false, contextLines: 0, maxResults: 2);
        Assert.Equal(2, limited.Count);
        Assert.Equal(("src/a.cs", 1), (limited[0].Path, limited[0].LineNumber));
        Assert.Equal(("src/a.cs", 4), (limited[1].Path, limited[1].LineNumber));
    }

    [Fact]
    public void Grep_SkipsBinaryAndLargeFiles_AndInvalidRegexThrows()
    {
        using var temp = new TempDirectory("w8-grep-");
        WriteBytes(temp.Root, "bin.dat", Encoding.UTF8.GetBytes("Alpha\0Beta"));
        WriteFile(temp.Root, "text.txt", "Alpha\n");
        var big = new byte[5 * 1024 * 1024 + 10];
        Array.Fill(big, (byte)'a');
        WriteBytes(temp.Root, "big.txt", big);

        var engine = new ManagedSearchEngine();
        var alphaMatches = engine.Grep(temp.Root, "Alpha", null, isRegex: false, caseSensitive: true, contextLines: 0);
        Assert.Equal(new[] { ("text.txt", 1) }, alphaMatches.Select(m => (m.Path, m.LineNumber)));

        var bigMatches = engine.Grep(temp.Root, "aaaa", null, isRegex: true, caseSensitive: true, contextLines: 0);
        Assert.Empty(bigMatches);

        Assert.ThrowsAny<ArgumentException>(() =>
            engine.Grep(temp.Root, "(", null, isRegex: true, caseSensitive: true, contextLines: 0));
    }

    [Fact]
    public void GitIgnore_RootRulesAreApplied()
    {
        using var temp = new TempDirectory("w8-ignore-");
        WriteFile(temp.Root, ".gitignore", "*.log\n!keep.log\nbuild/\n");
        WriteFile(temp.Root, "a.log", "x\n");
        WriteFile(temp.Root, "keep.log", "x\n");
        WriteFile(temp.Root, "sub/b.log", "x\n");
        WriteFile(temp.Root, "build/x.cs", "x\n");
        WriteFile(temp.Root, "src/c.cs", "x\n");

        var engine = new ManagedSearchEngine();

        Assert.Equal(new[] { "keep.log" }, engine.Glob(temp.Root, "*.log"));
        Assert.Equal(new[] { "src/c.cs" }, engine.Glob(temp.Root, "*.cs"));
    }

    [Fact]
    public void Grep_Utf16BomFile_IsNotTreatedAsBinary()
    {
        using var temp = new TempDirectory("w8-utf16-");
        var bytes = new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes("needle here\nother\n")).ToArray();
        WriteBytes(temp.Root, "utf16.txt", bytes);
        var engine = new ManagedSearchEngine();

        var matches = engine.Grep(temp.Root, "needle", null, isRegex: false, caseSensitive: true, contextLines: 0);

        var match = Assert.Single(matches);
        Assert.Equal("utf16.txt", match.Path);
        Assert.Contains("needle", match.Line);
    }

    [Fact]
    public void Grep_LargeFile_FirstFiveMatches_AllocatesUnderTwoMegabytes()
    {
        using var temp = new TempDirectory("w8-grep-alloc-");
        var line = new string('a', 62) + "\n";

        // Streaming scan target: near the 5 MiB per-file grep cap, five matches at the very end.
        var scan = new StringBuilder(5 * 1024 * 1024);
        while (scan.Length < (5 * 1024 * 1024) - 512)
        {
            scan.Append(line);
        }

        for (var i = 0; i < 5; i++)
        {
            scan.Append("needle ").Append(line);
        }

        WriteFile(temp.Root, "a-scan.txt", scan.ToString());

        // Oversized file above the 5 MiB grep cap: skipped without reading (existing behavior).
        var huge = new StringBuilder(10 * 1024 * 1024);
        while (huge.Length < 10 * 1024 * 1024)
        {
            huge.Append("needle ").Append(line);
        }

        WriteFile(temp.Root, "b-huge-10mb.txt", huge.ToString());
        var engine = new ManagedSearchEngine();

        // Warm up JIT and regex runner caches outside the measured window.
        var warm = engine.Grep(temp.Root, "needle", null, isRegex: false, caseSensitive: true, contextLines: 0, maxResults: 5);
        Assert.Equal(5, warm.Count);
        Assert.All(warm, m => Assert.Equal("a-scan.txt", m.Path));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var matches = engine.Grep(temp.Root, "needle", null, isRegex: false, caseSensitive: true, contextLines: 0, maxResults: 5);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(5, matches.Count);
        Assert.All(matches, m => Assert.Contains("needle", m.Line));
        Assert.True(
            allocated < 2 * 1024 * 1024,
            $"Grep over ~15MB of files allocated {allocated} bytes; expected streaming scan under 2MB.");
    }

    [Fact]
    public void Glob_OrderIsOrdinalAcrossDirectoryBoundaries_AndMaxResultsStopsEarly()
    {
        using var temp = new TempDirectory("w8-search-order-");
        WriteFile(temp.Root, "a-b.cs", "x\n");
        WriteFile(temp.Root, "a.cs", "x\n");
        WriteFile(temp.Root, "a/b.cs", "x\n");
        WriteFile(temp.Root, "a0/c.cs", "x\n");
        WriteFile(temp.Root, "aa.txt", "x\n");

        var engine = new ManagedSearchEngine();

        // Ordinal order compares the full relative path, not per-directory listings:
        // '-' (45) < '.' (46) < '/' (47) < '0' (48).
        Assert.Equal(
            new[] { "a-b.cs", "a.cs", "a/b.cs", "a0/c.cs" },
            engine.Glob(temp.Root, "*.cs"));
        Assert.Equal(
            new[] { "a-b.cs", "a.cs" },
            engine.Glob(temp.Root, "*.cs", maxResults: 2));
    }

    [Fact]
    public void Glob_IncludeHidden_IncludesDotEntriesButStillExcludesVcsDirectories()
    {
        using var temp = new TempDirectory("w8-hidden-");
        WriteFile(temp.Root, "src/a.cs", "x\n");
        WriteFile(temp.Root, ".hidden/b.cs", "x\n");
        WriteFile(temp.Root, ".env.cs", "x\n");
        WriteFile(temp.Root, ".git/c.cs", "x\n");

        var engine = new ManagedSearchEngine();

        Assert.Equal(new[] { "src/a.cs" }, engine.Glob(temp.Root, "*.cs"));
        Assert.Equal(
            new[] { ".env.cs", ".hidden/b.cs", "src/a.cs" },
            engine.Glob(temp.Root, "*.cs", includeHidden: true));
    }
}
