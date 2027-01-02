using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Wait.Cli.Config;

namespace Wait.Cli.Platform.Unix;

/// <summary>
/// Unix (Linux / macOS) process primitives using <c>posix_spawnp</c> with
/// <c>POSIX_SPAWN_SETPGROUP</c> so every child starts as its own process-group leader
/// (<c>pgid == pid</c>). Timeout, cancellation, and disposal signal the entire process group
/// (<c>kill(-pid, SIGTERM)</c> followed by <c>SIGKILL</c>), matching Windows Job Object semantics.
/// </summary>
public sealed partial class PosixProcessRunner : IProcessRunner
{
    private const short PosixSpawnSetPGroup = 0x02;
    private const short PosixSpawnCloexecDefaultDarwin = 0x4000;
    private const int LinuxOCloexec = 0x80000;
    private const int OReadOnly = 0;
    private const int SigTerm = 15;
    private const int SigKill = 9;
    private const int EIntr = 4;
    private const short PollIn = 0x0001;
    private const int FSetFd = 2;
    private const int FdCloexec = 1;

    // Generous opaque buffers covering glibc (336 / 80 bytes), musl, and Darwin (8-byte pointers).
    private const nuint SpawnAttrBufferBytes = 512;
    private const nuint FileActionsBufferBytes = 256;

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

        var args = new List<string>(shell.PrefixArgs.Count + 1);
        args.AddRange(shell.PrefixArgs);
        args.Add(command);

        PosixChildProcess child;
        try
        {
            child = SpawnCore(
                shell.FileName,
                args,
                workingDirectory,
                shell.Environment,
                redirectStdinPipe: false);
        }
        catch (Exception ex)
        {
            return new ProcessRunResult(-1, string.Empty, ex.Message, TimedOut: false, Cancelled: false);
        }

        await using (child.ConfigureAwait(false))
        {
            var stdout = new ProcessOutputPump.BoundedOutput(onStdout);
            var stderr = new ProcessOutputPump.BoundedOutput(onStderr);
            using var stdoutReader = new StreamReader(child.StandardOutput, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            using var stderrReader = new StreamReader(child.StandardError, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            var stdoutTask = ProcessOutputPump.PumpAsync(stdoutReader, stdout);
            var stderrTask = ProcessOutputPump.PumpAsync(stderrReader, stderr);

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
                await child.WaitForExitAsync(linked.Token).ConfigureAwait(false);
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

                await child.TerminateGroupGracefullyAsync().ConfigureAwait(false);
            }

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask)
                    .WaitAsync(TimeSpan.FromMilliseconds(250))
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A background descendant in the child's process group is still holding stdout/stderr
                // open after the main shell exited (e.g. "sleep 60 &"). Kill the group so we never
                // leak orphan descendants or pinned pipe-reader threads.
                await child.TerminateOrphanGroupAsync().ConfigureAwait(false);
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
            }
            catch
            {
                // Ignore read cancellation/IO errors during shutdown.
            }

            // Even when stdout/stderr reached EOF (e.g. "sleep 60 >/dev/null 2>&1 &"), terminate
            // any remaining process-group members still holding the inherited sentinel fd.
            await child.TerminateRemainingGroupIfAliveAsync().ConfigureAwait(false);

            return new ProcessRunResult(
                child.ExitCode ?? -1,
                stdout.ToString(),
                stderr.ToString(),
                timedOut,
                cancelled);
        }
    }

    public IChildProcess StartProcess(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        return SpawnCore(
            fileName,
            arguments,
            workingDirectory,
            environment,
            redirectStdinPipe: true);
    }

    private static unsafe PosixChildProcess SpawnCore(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        bool redirectStdinPipe)
    {
        string? resolvedWorkDir = null;
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            resolvedWorkDir = Path.GetFullPath(workingDirectory);
            if (!Directory.Exists(resolvedWorkDir))
            {
                throw new DirectoryNotFoundException($"Working directory does not exist: '{resolvedWorkDir}'.");
            }
        }

        int stdinRead = -1, stdinWrite = -1;
        int stdoutRead = -1, stdoutWrite = -1;
        int stderrRead = -1, stderrWrite = -1;
        int sentinelRead = -1, sentinelWrite = -1;

        var attr = IntPtr.Zero;
        var actions = IntPtr.Zero;
        var attrInitialized = false;
        var actionsInitialized = false;
        var allocatedStrings = new List<IntPtr>();
        var argvBuffer = IntPtr.Zero;
        var envpBuffer = IntPtr.Zero;

        var spawnedPid = 0;
        try
        {
            if (redirectStdinPipe)
            {
                CreatePipe(out stdinRead, out stdinWrite);
            }

            CreatePipe(out stdoutRead, out stdoutWrite);
            CreatePipe(out stderrRead, out stderrWrite);
            CreateSentinelPipe(out sentinelRead, out sentinelWrite);

            attr = (IntPtr)NativeMemory.AllocZeroed(SpawnAttrBufferBytes);
            var rc = PosixSpawnAttrInit(attr);
            if (rc != 0)
            {
                throw new Win32Exception(rc, $"posix_spawnattr_init failed (errno {rc}).");
            }

            attrInitialized = true;

            short flags = PosixSpawnSetPGroup;
            if (OperatingSystem.IsMacOS())
            {
                flags |= PosixSpawnCloexecDefaultDarwin;
            }

            rc = PosixSpawnAttrSetFlags(attr, flags);
            if (rc != 0)
            {
                throw new Win32Exception(rc, $"posix_spawnattr_setflags failed (errno {rc}).");
            }

            rc = PosixSpawnAttrSetPGroup(attr, 0);
            if (rc != 0)
            {
                throw new Win32Exception(rc, $"posix_spawnattr_setpgroup failed (errno {rc}).");
            }

            actions = (IntPtr)NativeMemory.AllocZeroed(FileActionsBufferBytes);
            rc = PosixSpawnFileActionsInit(actions);
            if (rc != 0)
            {
                throw new Win32Exception(rc, $"posix_spawn_file_actions_init failed (errno {rc}).");
            }

            actionsInitialized = true;

            if (redirectStdinPipe)
            {
                CheckSpawnAction(PosixSpawnFileActionsAddDup2(actions, stdinRead, 0), "adddup2(stdin)");
                if (stdinRead > 2)
                {
                    CheckSpawnAction(PosixSpawnFileActionsAddClose(actions, stdinRead), "addclose(stdinRead)");
                }

                if (stdinWrite > 2)
                {
                    CheckSpawnAction(PosixSpawnFileActionsAddClose(actions, stdinWrite), "addclose(stdinWrite)");
                }
            }
            else
            {
                var devNull = AllocUtf8("/dev/null", allocatedStrings);
                CheckSpawnAction(PosixSpawnFileActionsAddOpen(actions, 0, devNull, OReadOnly, 0), "addopen(/dev/null)");
            }

            CheckSpawnAction(PosixSpawnFileActionsAddDup2(actions, stdoutWrite, 1), "adddup2(stdout)");
            if (stdoutRead > 2)
            {
                CheckSpawnAction(PosixSpawnFileActionsAddClose(actions, stdoutRead), "addclose(stdoutRead)");
            }

            if (stdoutWrite > 2)
            {
                CheckSpawnAction(PosixSpawnFileActionsAddClose(actions, stdoutWrite), "addclose(stdoutWrite)");
            }

            CheckSpawnAction(PosixSpawnFileActionsAddDup2(actions, stderrWrite, 2), "adddup2(stderr)");
            if (stderrRead > 2)
            {
                CheckSpawnAction(PosixSpawnFileActionsAddClose(actions, stderrRead), "addclose(stderrRead)");
            }

            if (stderrWrite > 2)
            {
                CheckSpawnAction(PosixSpawnFileActionsAddClose(actions, stderrWrite), "addclose(stderrWrite)");
            }

            if (sentinelRead > 2)
            {
                CheckSpawnAction(PosixSpawnFileActionsAddClose(actions, sentinelRead), "addclose(sentinelRead)");
            }

            if (OperatingSystem.IsMacOS())
            {
                CheckSpawnAction(PosixSpawnFileActionsAddInheritNp(actions, sentinelWrite), "addinherit_np(sentinelWrite)");
            }

            if (resolvedWorkDir is not null)
            {
                var dirPtr = AllocUtf8(resolvedWorkDir, allocatedStrings);
                CheckSpawnAction(PosixSpawnFileActionsAddChdirNp(actions, dirPtr), "addchdir_np");
            }

            var filePtr = AllocUtf8(fileName, allocatedStrings);
            argvBuffer = BuildNullTerminatedArray(PrependFileName(fileName, arguments), allocatedStrings);
            envpBuffer = BuildNullTerminatedArray(BuildEnvironmentList(environment), allocatedStrings);

            rc = PosixSpawnP(out var pid, filePtr, actions, attr, argvBuffer, envpBuffer);
            if (rc != 0)
            {
                throw new Win32Exception(rc, $"Failed to start process '{fileName}' (errno {rc}).");
            }

            spawnedPid = pid;

            // Close child-side ends in parent; ownership of parent-side ends transfers to PosixChildProcess.
            CloseFd(ref stdinRead);
            CloseFd(ref stdoutWrite);
            CloseFd(ref stderrWrite);
            CloseFd(ref sentinelWrite);

            Stream stdinStream = redirectStdinPipe
                ? WrapFd(ref stdinWrite, FileAccess.Write)
                : Stream.Null;
            Stream stdoutStream = WrapFd(ref stdoutRead, FileAccess.Read);
            Stream stderrStream = WrapFd(ref stderrRead, FileAccess.Read);
            var ownedSentinelRead = sentinelRead;
            sentinelRead = -1;

            return new PosixChildProcess(pid, stdinStream, stdoutStream, stderrStream, ownedSentinelRead);
        }
        catch
        {
            if (spawnedPid > 0)
            {
                _ = KillNative(-spawnedPid, SigKill);
                _ = KillNative(spawnedPid, SigKill);
                _ = WaitPid(spawnedPid, out _, 0);
            }

            CloseFd(ref stdinRead);
            CloseFd(ref stdinWrite);
            CloseFd(ref stdoutRead);
            CloseFd(ref stdoutWrite);
            CloseFd(ref stderrRead);
            CloseFd(ref stderrWrite);
            CloseFd(ref sentinelRead);
            CloseFd(ref sentinelWrite);
            throw;
        }
        finally
        {
            if (actionsInitialized)
            {
                _ = PosixSpawnFileActionsDestroy(actions);
            }

            if (actions != IntPtr.Zero)
            {
                NativeMemory.Free((void*)actions);
            }

            if (attrInitialized)
            {
                _ = PosixSpawnAttrDestroy(attr);
            }

            if (attr != IntPtr.Zero)
            {
                NativeMemory.Free((void*)attr);
            }

            if (argvBuffer != IntPtr.Zero)
            {
                NativeMemory.Free((void*)argvBuffer);
            }

            if (envpBuffer != IntPtr.Zero)
            {
                NativeMemory.Free((void*)envpBuffer);
            }

            foreach (var ptr in allocatedStrings)
            {
                Marshal.ZeroFreeCoTaskMemUTF8(ptr);
            }
        }
    }

    private static unsafe void CreatePipe(out int readFd, out int writeFd)
    {
        var fds = stackalloc int[2];
        int rc;
        if (OperatingSystem.IsLinux())
        {
            rc = Pipe2(fds, LinuxOCloexec);
        }
        else
        {
            rc = Pipe(fds);
        }

        if (rc != 0)
        {
            var err = Marshal.GetLastPInvokeError();
            throw new Win32Exception(err, $"pipe failed (errno {err}).");
        }

        readFd = fds[0];
        writeFd = fds[1];
    }

    /// <summary>
    /// Creates a sentinel pipe whose write end is inherited across exec by the child process group
    /// (and never written to). As long as any descendant holds the write end open, polling the
    /// parent's read end reports not-EOF, proving pgid == pid is still live and safe to signal.
    /// </summary>
    private static unsafe void CreateSentinelPipe(out int readFd, out int writeFd)
    {
        var fds = stackalloc int[2];
        var rc = Pipe(fds);
        if (rc != 0)
        {
            var err = Marshal.GetLastPInvokeError();
            throw new Win32Exception(err, $"pipe(sentinel) failed (errno {err}).");
        }

        // Keep readFd close-on-exec in the parent; leave writeFd inheritable for the child group.
        _ = Fcntl(fds[0], FSetFd, FdCloexec);
        readFd = fds[0];
        writeFd = fds[1];
    }

    private static void CheckSpawnAction(int rc, string name)
    {
        if (rc != 0)
        {
            throw new Win32Exception(rc, $"posix_spawn_file_actions_{name} failed (errno {rc}).");
        }
    }

    private static FileStream WrapFd(ref int fd, FileAccess access)
    {
        var owned = fd;
        fd = -1;
        var handle = new SafeFileHandle(new IntPtr(owned), ownsHandle: true);
        return new FileStream(handle, access, bufferSize: 4096, isAsync: false);
    }

    private static void CloseFd(ref int fd)
    {
        if (fd >= 0)
        {
            _ = Close(fd);
            fd = -1;
        }
    }

    private static IntPtr AllocUtf8(string value, List<IntPtr> tracker)
    {
        var ptr = Marshal.StringToCoTaskMemUTF8(value);
        tracker.Add(ptr);
        return ptr;
    }

    private static unsafe IntPtr BuildNullTerminatedArray(List<string> items, List<IntPtr> tracker)
    {
        var byteCount = checked((nuint)(items.Count + 1) * (nuint)IntPtr.Size);
        var array = (IntPtr*)NativeMemory.AllocZeroed(byteCount);
        for (var i = 0; i < items.Count; i++)
        {
            array[i] = AllocUtf8(items[i], tracker);
        }

        array[items.Count] = IntPtr.Zero;
        return (IntPtr)array;
    }

    private static List<string> PrependFileName(string fileName, IReadOnlyList<string> arguments)
    {
        var list = new List<string>(arguments.Count + 1) { fileName };
        foreach (var arg in arguments)
        {
            list.Add(arg);
        }

        return list;
    }

    private static List<string> BuildEnvironmentList(IReadOnlyDictionary<string, string>? overrides)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string val)
            {
                env[key] = val;
            }
        }

        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                env[key] = value;
            }
        }

        var result = new List<string>(env.Count);
        foreach (var (key, value) in env)
        {
            result.Add($"{key}={value}");
        }

        return result;
    }

    private static int DecodeWaitStatus(int status)
    {
        var termSig = status & 0x7F;
        if (termSig == 0)
        {
            return (status >> 8) & 0xFF;
        }

        return 128 + termSig;
    }

    private sealed class PosixChildProcess : IChildProcess
    {
        private readonly int _pid;
        private readonly Task<int> _reapTask;
        private int _sentinelReadFd;
        private int _reaped;
        private int _exitCode;
        private int _disposed;

        public PosixChildProcess(int pid, Stream stdin, Stream stdout, Stream stderr, int sentinelReadFd)
        {
            _pid = pid;
            _sentinelReadFd = sentinelReadFd;
            StandardInput = stdin;
            StandardOutput = stdout;
            StandardError = stderr;
            _reapTask = Task.Factory.StartNew(
                Reap,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        public int ProcessId => _pid;

        public bool HasExited => Volatile.Read(ref _reaped) != 0;

        public int? ExitCode => Volatile.Read(ref _reaped) != 0 ? Volatile.Read(ref _exitCode) : null;

        public Stream StandardInput { get; }
        public Stream StandardOutput { get; }
        public Stream StandardError { get; }

        public async Task WaitForExitAsync(CancellationToken ct)
        {
            await _reapTask.WaitAsync(ct).ConfigureAwait(false);
        }

        public void Kill()
        {
            if (Volatile.Read(ref _reaped) != 0)
            {
                return;
            }

            SignalGroup(SigKill);
        }

        public async Task TerminateGroupGracefullyAsync()
        {
            if (Volatile.Read(ref _reaped) != 0)
            {
                return;
            }

            SignalGroup(SigTerm);
            try
            {
                await _reapTask.WaitAsync(TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
            }

            if (Volatile.Read(ref _reaped) == 0)
            {
                SignalGroup(SigKill);
                try
                {
                    await _reapTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (Volatile.Read(ref _reaped) == 0)
            {
                await TerminateGroupGracefullyAsync().ConfigureAwait(false);
            }

            await TerminateRemainingGroupIfAliveAsync().ConfigureAwait(false);

            var sentinelFd = Interlocked.Exchange(ref _sentinelReadFd, -1);
            if (sentinelFd >= 0)
            {
                _ = Close(sentinelFd);
            }

            SafeDisposeStream(StandardInput);
            SafeDisposeStream(StandardOutput);
            SafeDisposeStream(StandardError);
        }

        private readonly object _reapLock = new();

        public async Task TerminateOrphanGroupAsync()
        {
            // Called only when pipes remain open after exit, proving a member of pgid == _pid is
            // still alive (so the kernel cannot have reused _pid for an unrelated process group).
            _ = KillNative(-_pid, SigTerm);
            await Task.Delay(100).ConfigureAwait(false);
            _ = KillNative(-_pid, SigKill);
        }

        public async Task TerminateRemainingGroupIfAliveAsync()
        {
            if (!IsSentinelAlive())
            {
                return;
            }

            // A descendant still holds the inherited sentinel write end, proving pgid == _pid
            // cannot have been reused for an unrelated process group.
            _ = KillNative(-_pid, SigTerm);
            var deadline = Environment.TickCount64 + 150;
            while (IsSentinelAlive() && Environment.TickCount64 < deadline)
            {
                await Task.Delay(15).ConfigureAwait(false);
            }

            if (IsSentinelAlive())
            {
                _ = KillNative(-_pid, SigKill);
            }
        }

        private unsafe bool IsSentinelAlive()
        {
            var fd = Volatile.Read(ref _sentinelReadFd);
            if (fd < 0)
            {
                return false;
            }

            var pfd = new PollFd { Fd = fd, Events = PollIn, Revents = 0 };
            while (true)
            {
                var rc = Poll(&pfd, 1, 0);
                if (rc == 0)
                {
                    // No POLLHUP / POLLERR: at least one descendant still holds the write end open.
                    return true;
                }

                if (rc < 0 && Marshal.GetLastPInvokeError() == EIntr)
                {
                    continue;
                }

                return false;
            }
        }

        private void SignalGroup(int signal)
        {
            lock (_reapLock)
            {
                if (Volatile.Read(ref _reaped) != 0)
                {
                    return;
                }

                // Negative PID targets the entire process group whose pgid == _pid.
                _ = KillNative(-_pid, signal);
                _ = KillNative(_pid, signal);
            }
        }

        private int Reap()
        {
            while (true)
            {
                var res = WaitPid(_pid, out var status, 0);
                if (res == _pid)
                {
                    var code = DecodeWaitStatus(status);
                    lock (_reapLock)
                    {
                        Volatile.Write(ref _exitCode, code);
                        Volatile.Write(ref _reaped, 1);
                    }

                    return code;
                }

                if (res == -1)
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err == EIntr)
                    {
                        continue;
                    }
                }

                lock (_reapLock)
                {
                    Volatile.Write(ref _exitCode, -1);
                    Volatile.Write(ref _reaped, 1);
                }

                return -1;
            }
        }

        private static void SafeDisposeStream(Stream stream)
        {
            try
            {
                stream.Dispose();
            }
            catch
            {
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static unsafe partial int Poll(PollFd* fds, uint nfds, int timeout);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int Fcntl(int fd, int cmd, int arg);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addinherit_np")]
    private static partial int PosixSpawnFileActionsAddInheritNp(IntPtr actions, int fd);

    [LibraryImport("libc", EntryPoint = "pipe", SetLastError = true)]
    private static unsafe partial int Pipe(int* fds);

    [LibraryImport("libc", EntryPoint = "pipe2", SetLastError = true)]
    private static unsafe partial int Pipe2(int* fds, int flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int KillNative(int pid, int sig);

    [LibraryImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    private static partial int WaitPid(int pid, out int status, int options);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_init")]
    private static partial int PosixSpawnAttrInit(IntPtr attr);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_destroy")]
    private static partial int PosixSpawnAttrDestroy(IntPtr attr);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setflags")]
    private static partial int PosixSpawnAttrSetFlags(IntPtr attr, short flags);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setpgroup")]
    private static partial int PosixSpawnAttrSetPGroup(IntPtr attr, int pgroup);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
    private static partial int PosixSpawnFileActionsInit(IntPtr actions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
    private static partial int PosixSpawnFileActionsDestroy(IntPtr actions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
    private static partial int PosixSpawnFileActionsAddDup2(IntPtr actions, int fd, int newFd);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addclose")]
    private static partial int PosixSpawnFileActionsAddClose(IntPtr actions, int fd);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addopen")]
    private static partial int PosixSpawnFileActionsAddOpen(IntPtr actions, int fd, IntPtr path, int oFlag, uint mode);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir_np")]
    private static partial int PosixSpawnFileActionsAddChdirNp(IntPtr actions, IntPtr path);

    [LibraryImport("libc", EntryPoint = "posix_spawnp")]
    private static partial int PosixSpawnP(
        out int pid,
        IntPtr file,
        IntPtr fileActions,
        IntPtr attrp,
        IntPtr argv,
        IntPtr envp);
}
