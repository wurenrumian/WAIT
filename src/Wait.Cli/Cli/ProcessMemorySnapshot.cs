using System.Diagnostics;

namespace Wait.Cli.Cli;

/// <summary>Shared process memory snapshot used by <c>w8 memory</c> and <c>w8 bench</c>.</summary>
public sealed record ProcessMemorySnapshot(
    int Pid,
    double WorkingSetMb,
    double PeakWorkingSetMb,
    double PrivateBytesMb,
    double ManagedHeapMb,
    double GcCommittedMb,
    int GcGen0,
    int GcGen1,
    int GcGen2)
{
    private const double BytesPerMb = 1024.0 * 1024.0;

    /// <summary>
    /// Takes a post-aggressive-GC snapshot. The process lifetime peak is sampled before the
    /// collection so a scenario's peak working set is not hidden by the collection itself.
    /// </summary>
    public static ProcessMemorySnapshot Capture()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var peakBefore = process.PeakWorkingSet64;

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        process.Refresh();
        var workingSetBytes = process.WorkingSet64;
        // On macOS, Process.PeakWorkingSet64 is not populated by CoreCLR (returns 0);
        // ensure peak is never below the observed working set.
        var peakBytes = Math.Max(Math.Max(peakBefore, process.PeakWorkingSet64), workingSetBytes);
        var privateBytes = process.PrivateMemorySize64;
        var managedBytes = GC.GetTotalMemory(forceFullCollection: false);
        var committedBytes = GC.GetGCMemoryInfo().TotalCommittedBytes;

        return new ProcessMemorySnapshot(
            process.Id,
            workingSetBytes / BytesPerMb,
            peakBytes / BytesPerMb,
            privateBytes / BytesPerMb,
            managedBytes / BytesPerMb,
            committedBytes / BytesPerMb,
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2));
    }
}
