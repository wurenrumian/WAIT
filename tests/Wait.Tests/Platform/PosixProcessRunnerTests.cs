using System.Diagnostics;
using System.Globalization;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Platform.Unix;
using Xunit;

namespace Wait.Tests.Platform;

[Collection("TimingSensitive")]
public sealed class PosixProcessRunnerTests
{
    private static ShellPlan ShPlan() => ShellResolver.Resolve(new ShellConfig { Kind = "sh" });

    [Fact]
    public async Task RunShellAsync_EchoReturnsZeroAndStdout()
    {
        if (OperatingSystem.IsWindows()) return;

        var runner = new PosixProcessRunner();
        var lines = new List<string>();

        var result = await runner.RunShellAsync(ShPlan(), "echo hello", null, CancellationToken.None, onStdout: lines.Add);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hello", result.Stdout);
        Assert.False(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.Contains(lines, l => l.Contains("hello"));
        Assert.Equal(string.Empty, result.Stderr);
    }

    [Fact]
    public async Task RunShellAsync_TimeoutKillsProcessAndReturnsPromptly()
    {
        if (OperatingSystem.IsWindows()) return;

        var runner = new PosixProcessRunner();
        var stopwatch = Stopwatch.StartNew();

        var result = await runner.RunShellAsync(ShPlan(), "sleep 10", null, CancellationToken.None, timeoutMs: 250);

        stopwatch.Stop();
        Assert.True(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5), $"Timeout took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task RunShellAsync_CancellationKillsGrandchildTree()
    {
        if (OperatingSystem.IsWindows()) return;

        var runner = new PosixProcessRunner();
        using var temp = new TempDirectory("w8-posix-tree-");
        var parentPidFile = temp.Combine("parent.pid");
        var grandPidFile = temp.Combine("grand.pid");

        var command =
            $"echo $$ > '{parentPidFile}'; " +
            $"(sleep 30) & echo $! > '{grandPidFile}'; " +
            "sleep 30";

        var parentPid = 0;
        var grandPid = 0;
        using var cts = new CancellationTokenSource();
        try
        {
            var runTask = runner.RunShellAsync(ShPlan(), command, temp.Root, cts.Token, timeoutMs: 30000);
            Assert.True(
                await WaitForPidFilesAsync(parentPidFile, grandPidFile, TimeSpan.FromSeconds(10)),
                "Parent/grandchild PID files were not written before cancellation.");
            parentPid = int.Parse(File.ReadAllText(parentPidFile).Trim(), CultureInfo.InvariantCulture);
            grandPid = int.Parse(File.ReadAllText(grandPidFile).Trim(), CultureInfo.InvariantCulture);
            cts.CancelAfter(50);

            var result = await runTask;
            Assert.True(result.Cancelled);
            Assert.False(result.TimedOut);
            Assert.True(
                await ProcessTestUtil.WaitUntilProcessGoneAsync(parentPid, TimeSpan.FromSeconds(5)),
                $"Parent process {parentPid} still alive after PGID termination.");
            Assert.True(
                await ProcessTestUtil.WaitUntilProcessGoneAsync(grandPid, TimeSpan.FromSeconds(5)),
                $"Grandchild process {grandPid} still alive after PGID termination.");
        }
        finally
        {
            cts.Cancel();
            foreach (var pid in new[] { parentPid, grandPid })
            {
                if (pid > 0 && ProcessTestUtil.IsProcessAlive(pid))
                {
                    try
                    {
                        using var proc = Process.GetProcessById(pid);
                        proc.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    [Fact]
    public async Task RunShellAsync_DoesNotConsumeParentStdin()
    {
        if (OperatingSystem.IsWindows()) return;

        var runner = new PosixProcessRunner();
        var result = await runner.RunShellAsync(
            ShPlan(),
            "cat >/dev/null && echo stdin-eof-ok",
            null,
            CancellationToken.None,
            timeoutMs: 5000);

        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("stdin-eof-ok", result.Stdout);
    }

    [Fact]
    public async Task StartProcess_StreamsOutputAndDisposeKillsImmediately()
    {
        if (OperatingSystem.IsWindows()) return;

        var runner = new PosixProcessRunner();
        var child = runner.StartProcess("/bin/sh", ["-c", "echo hi; sleep 30"]);
        var pid = child.ProcessId;
        Assert.True(pid > 0);

        using var reader = new StreamReader(child.StandardOutput);
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("hi", line?.Trim());
        Assert.False(child.HasExited);

        var stopwatch = Stopwatch.StartNew();
        await child.DisposeAsync();
        stopwatch.Stop();

        Assert.True(stopwatch.ElapsedMilliseconds < 1000, $"DisposeAsync took {stopwatch.ElapsedMilliseconds}ms.");
        Assert.True(
            await ProcessTestUtil.WaitUntilProcessGoneAsync(pid, TimeSpan.FromSeconds(3)),
            $"Child process {pid} survived DisposeAsync.");
    }

    private static async Task<bool> WaitForPidFilesAsync(string parentPidFile, string grandPidFile, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (TryReadPid(parentPidFile, out _) && TryReadPid(grandPidFile, out _))
            {
                return true;
            }

            await Task.Delay(25);
        }

        return false;
    }

    private static bool TryReadPid(string path, out int pid)
    {
        pid = 0;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            return int.TryParse(
                File.ReadAllText(path).Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out pid) && pid > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
