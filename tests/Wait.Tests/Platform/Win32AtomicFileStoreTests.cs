using System.Text;
using Wait.Cli.Platform.Windows;
using Xunit;

namespace Wait.Tests.Platform;

public sealed class Win32AtomicFileStoreTests
{
    [Fact]
    public void WriteAllText_CreatesNestedDirectories_NoBom_AndOverwrites()
    {
        using var temp = new TempDirectory();
        var store = new Win32AtomicFileStore();
        var path = temp.Combine("a", "b", "nested.txt");

        store.WriteAllText(path, "first");
        Assert.True(File.Exists(path));
        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal("first", Encoding.UTF8.GetString(bytes));
        Assert.Equal("first", store.ReadAllTextOrNull(path));

        store.WriteAllText(path, "second-longer-content");
        Assert.Equal("second-longer-content", store.ReadAllTextOrNull(path));

        store.WriteAllText(path, "x");
        Assert.Equal("x", store.ReadAllTextOrNull(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp-*"));
    }

    [Fact]
    public void WriteAllBytes_WritesExactBytes()
    {
        using var temp = new TempDirectory();
        var store = new Win32AtomicFileStore();
        var path = temp.Combine("bytes.bin");
        var payload = new byte[] { 0, 1, 2, 255, 254 };

        store.WriteAllBytes(path, payload);

        Assert.Equal(payload, File.ReadAllBytes(path));
    }

    [Fact]
    public void ReadAllTextOrNull_ReturnsNullWhenMissing()
    {
        using var temp = new TempDirectory();
        var store = new Win32AtomicFileStore();
        Assert.Null(store.ReadAllTextOrNull(temp.Combine("missing.txt")));
    }

    [Fact]
    public async Task ConcurrentWrites_LeaveCompleteContent()
    {
        using var temp = new TempDirectory();
        var store = new Win32AtomicFileStore();
        var path = temp.Combine("concurrent.txt");
        var contents = Enumerable.Range(0, 8)
            .Select(i => new string((char)('a' + i), 4096) + i)
            .ToArray();

        await Task.WhenAll(contents.Select(c => Task.Run(() => store.WriteAllText(path, c))));

        var final = store.ReadAllTextOrNull(path);
        Assert.NotNull(final);
        Assert.Contains(final, contents);
    }
}
