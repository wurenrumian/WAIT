using Wait.Cli.Platform.Unix;
using Wait.Cli.Platform.Windows;

namespace Wait.Cli.Platform;

/// <summary>
/// Selects OS-native platform primitives. <see cref="OperatingSystem.IsWindows"/> and
/// <see cref="OperatingSystem.IsMacOS"/> are feature-switch intrinsics in .NET NativeAOT, so
/// unused OS backends are trimmed out per RID at publish time.
/// </summary>
public static class PlatformServices
{
    public static IProcessRunner CreateProcessRunner() =>
        OperatingSystem.IsWindows()
            ? new Win32JobProcessRunner()
            : new PosixProcessRunner();

    public static IAtomicFileStore CreateAtomicFileStore() =>
        new AtomicFileStore();

    public static IImageCodec CreateImageCodec()
    {
        if (OperatingSystem.IsWindows())
        {
            return new Win32WicImageCodec();
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacImageIoCodec();
        }

        return new StbImageCodec();
    }

    public static ISearchEngine CreateSearchEngine() =>
        new ManagedSearchEngine();
}
