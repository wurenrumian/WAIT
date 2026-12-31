using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Wait.Cli.Cli;
using Wait.Cli.Config;

namespace Wait.Cli.Platform.Windows;

/// <summary>
/// Windows process primitives backed by Job Objects with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE.
/// Every child (and its descendants) lives in its own job so timeout/cancel/dispose kills the whole tree.
/// </summary>
public sealed partial class Win32JobProcessRunner : IProcessRunner
{
    private const int JobObjectExtendedLimitInfoClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int OutputLimitChars = 8 * 1024 * 1024;
    private const int OutputKeepChars = 4 * 1024 * 1024;
    private const string TruncationMarker = "\n[...output truncated...]";

    public async Task<ProcessRunResult> RunShellAsync(
        ShellPlan shell,
        string command,
        string? workingDirectory,
        CancellationToken ct,
        int? timeoutMs = null,
        Action<string>? onStdout = null,
        Action<string>? onStderr = null)
    {
        if (ct.IsCancellationRequested)
        {
            return new ProcessRunResult(-1, string.Empty, string.Empty, TimedOut: false, Cancelled: true);
        }

        var psi = new ProcessStartInfo
        {
            FileName = shell.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }

        foreach (var arg in shell.PrefixArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.ArgumentList.Add(command);

        if (shell.Environment is not null)
        {
            foreach (var pair in shell.Environment)
            {
                psi.Environment[pair.Key] = pair.Value;
            }
        }

        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start process '{shell.FileName}'.");
        }
        catch (Exception ex)
        {
            return new ProcessRunResult(-1, string.Empty, ex.Message, TimedOut: false, Cancelled: false);
        }

        SafeJobHandle? job = null;
        var jobAssigned = false;
        try
        {
            // Close the redirected stdin immediately: a shell started under `w8 acp` must never
            // inherit (or compete for) the parent's ACP stdin pipe.
            try
            {
                proc.StandardInput.Close();
            }
            catch
            {
                // Best effort; process may have exited already.
            }

            try
            {
                job = CreateKillOnCloseJob();
                if (job is not null)
                {
                    jobAssigned = AssignProcessToJobObject(job, proc.Handle);
                    if (!jobAssigned)
                    {
                        job.Dispose();
                        job = null;
                    }
                }
            }
            catch
            {
                job?.Dispose();
                job = null;
                jobAssigned = false;
            }

            var stdout = new BoundedOutput(onStdout);
            var stderr = new BoundedOutput(onStderr);
            var stdoutTask = PumpAsync(proc.StandardOutput, stdout);
            var stderrTask = PumpAsync(proc.StandardError, stderr);

            var effectiveTimeout = timeoutMs ?? shell.TimeoutMs;
            using var timeoutCts = new CancellationTokenSource();
            if (effectiveTimeout > 0)
            {
                timeoutCts.CancelAfter(effectiveTimeout);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            var timedOut = false;
            var cancelled = false;
            try
            {
                await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                }
                else
                {
                    timedOut = true;
                }

                KillTree(proc, job, jobAssigned);
                try
                {
                    await proc.WaitForExitAsync(CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(2))
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Best effort; job termination already issued.
                }
            }

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask)
                    .WaitAsync(TimeSpan.FromSeconds(2))
                    .ConfigureAwait(false);
            }
            catch
            {
                // Pipes may still be held open by an unkillable descendant; do not block the tool call.
            }

            var exitCode = -1;
            try
            {
                if (proc.HasExited)
                {
                    exitCode = proc.ExitCode;
                }
            }
            catch
            {
                exitCode = -1;
            }

            return new ProcessRunResult(exitCode, stdout.ToString(), stderr.ToString(), timedOut, cancelled);
        }
        finally
        {
            job?.Dispose();
            proc.Dispose();
        }
    }

    public IChildProcess StartProcess(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                psi.Environment[pair.Key] = pair.Value;
            }
        }

        var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start process '{fileName}'.");
        SafeJobHandle? job = null;
        var assigned = false;
        try
        {
            job = CreateKillOnCloseJob();
            if (job is not null)
            {
                assigned = AssignProcessToJobObject(job, proc.Handle);
                if (!assigned)
                {
                    job.Dispose();
                    job = null;
                }
            }

            return new Win32ChildProcess(proc, job, assigned);
        }
        catch
        {
            // Never leak a started child or job handle when setup fails after Process.Start.
            job?.Dispose();
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Process may have already exited.
            }

            proc.Dispose();
            throw;
        }
    }

    private static async Task PumpAsync(StreamReader reader, BoundedOutput output)
    {
        var buffer = new char[4096];
        var line = new StringBuilder(256);
        var skipLineFeed = false;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                for (var i = 0; i < read; i++)
                {
                    var ch = buffer[i];
                    if (ch == '\r')
                    {
                        output.AddLine(line.ToString());
                        line.Clear();
                        skipLineFeed = true;
                        continue;
                    }

                    if (ch == '\n')
                    {
                        if (skipLineFeed)
                        {
                            skipLineFeed = false;
                            continue;
                        }

                        output.AddLine(line.ToString());
                        line.Clear();
                        continue;
                    }

                    skipLineFeed = false;
                    if (line.Length < OutputLimitChars)
                    {
                        line.Append(ch);
                    }
                }
            }

            if (line.Length > 0)
            {
                output.AddLine(line.ToString());
            }
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void KillTree(Process proc, SafeJobHandle? job, bool jobAssigned)
    {
        try
        {
            if (jobAssigned && job is not null && !job.IsInvalid && TerminateJobObject(job, 1))
            {
                return;
            }
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process may have already exited.
        }
    }

    private static SafeJobHandle? CreateKillOnCloseJob()
    {
        var raw = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (raw == IntPtr.Zero || raw == new IntPtr(-1))
        {
            return null;
        }

        var job = new SafeJobHandle(raw, ownsHandle: true);
        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose,
            },
        };
        var size = (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInfoClass, ref info, size))
        {
            job.Dispose();
            return null;
        }

        return job;
    }

    private sealed class BoundedOutput
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _builder = new();
        private readonly Action<string>? _onLine;
        private bool _truncated;

        public BoundedOutput(Action<string>? onLine)
        {
            _onLine = onLine;
        }

        public void AddLine(string line)
        {
            _onLine?.Invoke(line);
            lock (_gate)
            {
                if (_truncated)
                {
                    return;
                }

                if (_builder.Length + line.Length + 1 > OutputLimitChars)
                {
                    var keep = Math.Min(OutputKeepChars, _builder.Length);
                    _builder.Length = keep;
                    _builder.Append(TruncationMarker);
                    _truncated = true;
                    return;
                }

                _builder.Append(line).Append('\n');
            }
        }

        public override string ToString()
        {
            lock (_gate)
            {
                return _builder.ToString();
            }
        }
    }

    private sealed class Win32ChildProcess : IChildProcess
    {
        private readonly Process _process;
        private readonly bool _jobAssigned;
        private SafeJobHandle? _job;
        private int _disposed;

        public Win32ChildProcess(Process process, SafeJobHandle? job, bool jobAssigned)
        {
            _process = process;
            _job = job;
            _jobAssigned = jobAssigned;
        }

        public int ProcessId => _process.Id;

        public bool HasExited
        {
            get
            {
                try
                {
                    return _process.HasExited;
                }
                catch
                {
                    return true;
                }
            }
        }

        public int? ExitCode
        {
            get
            {
                try
                {
                    return _process.HasExited ? _process.ExitCode : null;
                }
                catch
                {
                    return null;
                }
            }
        }

        public Stream StandardInput => _process.StandardInput.BaseStream;

        public Stream StandardOutput => _process.StandardOutput.BaseStream;

        public Stream StandardError => _process.StandardError.BaseStream;

        public Task WaitForExitAsync(CancellationToken ct) => _process.WaitForExitAsync(ct);

        public void Kill()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            KillCore();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // Kill before releasing the job handle / process: a close-only path would wait out
            // the full 2s exit grace period before KILL_ON_JOB_CLOSE finally fires.
            KillCore();

            try
            {
                await _process.WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(2))
                    .ConfigureAwait(false);
            }
            catch
            {
            }

            var job = Interlocked.Exchange(ref _job, null);
            job?.Dispose();
            _process.Dispose();
        }

        private void KillCore()
        {
            var job = Volatile.Read(ref _job);
            if (_jobAssigned && job is not null && !job.IsInvalid)
            {
                try
                {
                    if (TerminateJobObject(job, 1))
                    {
                        return;
                    }
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }

            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already exited or disposed.
            }
        }
    }

    /// <summary>
    /// Owns a job-object handle so concurrent <see cref="Win32ChildProcess.Kill"/> and
    /// disposal can never close a handle still in use by a P/Invoke call.
    /// </summary>
    internal sealed partial class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle(IntPtr handle, bool ownsHandle)
            : base(ownsHandle)
        {
            SetHandle(handle);
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(IntPtr hObject);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static partial IntPtr CreateJobObjectW(IntPtr lpJobAttributes, IntPtr lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(
        SafeJobHandle hJob,
        int infoClass,
        ref JobObjectExtendedLimitInformation info,
        uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeJobHandle hJob, IntPtr hProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(SafeJobHandle hJob, uint exitCode);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}

/// <summary>Resolves configured shell settings into a concrete executable + prefix argv + environment.</summary>
public static class ShellResolver
{
    public static ShellPlan Resolve(ShellConfig config)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WAIT v0 shell execution supports Windows only.");
        }

        var rawKind = string.IsNullOrWhiteSpace(config.Kind) ? "auto" : config.Kind.Trim();
        var kind = rawKind.ToLowerInvariant();
        var timeoutMs = config.TimeoutMs > 0 ? config.TimeoutMs : 120000;

        switch (kind)
        {
            case "auto":
            {
                var (detectedKind, detectedPath) = DoctorCommand.DetectAutoShell();
                if (string.Equals(detectedKind, "git-bash", StringComparison.OrdinalIgnoreCase))
                {
                    return BuildGitBash(config.Path ?? detectedPath, config.Args, timeoutMs);
                }

                return BuildCmd(config.Path ?? detectedPath, config.Args, timeoutMs);
            }
            case "git-bash":
            {
                var path = !string.IsNullOrWhiteSpace(config.Path) ? config.Path : FindGitBash();
                return BuildGitBash(path, config.Args, timeoutMs);
            }
            case "cmd":
            {
                var comspec = Environment.GetEnvironmentVariable("ComSpec");
                var path = config.Path ?? (string.IsNullOrWhiteSpace(comspec) ? @"C:\Windows\System32\cmd.exe" : comspec);
                return BuildCmd(path, config.Args, timeoutMs);
            }
            case "powershell":
            {
                var path = !string.IsNullOrWhiteSpace(config.Path) ? config.Path : "powershell.exe";
                return new ShellPlan(
                    "powershell",
                    path,
                    AsArgs(config.Args, "-NoProfile", "-NonInteractive", "-Command"),
                    timeoutMs);
            }
            case "pwsh":
            {
                var path = !string.IsNullOrWhiteSpace(config.Path) ? config.Path : "pwsh.exe";
                return new ShellPlan(
                    "pwsh",
                    path,
                    AsArgs(config.Args, "-NoProfile", "-NonInteractive", "-Command"),
                    timeoutMs);
            }
            default:
            {
                // Explicit executable path supplied as Kind (or Path).
                var file = !string.IsNullOrWhiteSpace(config.Path) ? config.Path : rawKind;
                return new ShellPlan(
                    "custom",
                    file,
                    AsArgs(config.Args, "-c"),
                    timeoutMs);
            }
        }
    }

    private static IReadOnlyList<string> AsArgs(List<string>? args, params string[] fallback)
    {
        return args is not null ? args : fallback;
    }

    private static ShellPlan BuildGitBash(string? path, List<string>? args, int timeoutMs)
    {
        var file = string.IsNullOrWhiteSpace(path) ? FindGitBash() : path;
        IReadOnlyDictionary<string, string> env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MSYS_NO_PATHCONV"] = "1",
            ["MSYS2_ARG_CONV_EXCL"] = "*",
        };
        return new ShellPlan("git-bash", file, AsArgs(args, "-c"), timeoutMs, env);
    }

    private static ShellPlan BuildCmd(string path, List<string>? args, int timeoutMs)
    {
        return new ShellPlan("cmd", path, AsArgs(args, "/d", "/s", "/c"), timeoutMs);
    }

    private static string FindGitBash()
    {
        var (kind, path) = DoctorCommand.DetectAutoShell();
        if (string.Equals(kind, "git-bash", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
        {
            return path;
        }

        throw new InvalidOperationException("Git Bash was not found. Set shell.path explicitly.");
    }
}
