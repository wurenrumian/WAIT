using Wait.Cli.Context;

namespace Wait.Tests.Context;

internal sealed class TempOverflow : IDisposable
{
    public string Directory { get; }
    public OverflowStore Store { get; }

    public TempOverflow()
    {
        Directory = Path.Combine(Path.GetTempPath(), "wait-tests-" + Guid.NewGuid().ToString("N"));
        Store = new OverflowStore(Directory);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(Directory))
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
