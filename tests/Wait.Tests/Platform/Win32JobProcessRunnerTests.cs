using System.Diagnostics;
using System.Globalization;
using Wait.Cli.Config;
using Wait.Cli.Platform.Windows;
using Xunit;

namespace Wait.Tests.Platform;

[Collection("TimingSensitive")]
public sealed class Win32JobProcessRunnerTests
{
    private static ShellPlan AutoPlan() => ShellResolver.Resolve(new ShellConfig { Kind = "auto" });

    private static string SlowCommand(ShellPlan plan) =>
        plan.Kind == "git-bash" ? "sleep 10" : "ping -n 20 127.0.0.1 >nul";

    [Fact]
    public async Task RunShellAsync_EchoReturnsZeroAndStdout()
    {
        var runner = new Win32JobProcessRunner();
        var plan = AutoPlan();
        var lines = new List<string>();

        var result = await runner.RunShellAsync(plan, "echo hello", null, CancellationToken.None, onStdout: lines.Add);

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
        var runner = new Win32JobProcessRunner();
        var plan = AutoPlan();
        var stopwatch = Stopwatch.StartNew();

        var result = await runner.RunShellAsync(plan, SlowCommand(plan), null, CancellationToken.None, timeoutMs: 300);

        stopwatch.Stop();
        Assert.True(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5), $"Timeout took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task RunShellAsync_CancellationKillsProcess()
    {
        var runner = new Win32JobProcessRunner();
        var plan = AutoPlan();
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(200);
        var stopwatch = Stopwatch.StartNew();

        var result = await runner.RunShellAsync(plan, SlowCommand(plan), null, cts.Token, timeoutMs: 10000);

        stopwatch.Stop();
        Assert.True(result.Cancelled);
        Assert.False(result.TimedOut);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5), $"Cancel took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task RunShellAsync_PreCancelledTokenReturnsImmediately()
    {
        var runner = new Win32JobProcessRunner();
        var plan = AutoPlan();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await runner.RunShellAsync(plan, "echo hello", null, cts.Token);

        Assert.True(result.Cancelled);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task RunShellAsync_TimeoutKillsGrandchildTree()
    {
        var runner = new Win32JobProcessRunner();
        var plan = AutoPlan();
        using var temp = new TempDirectory("w8-tree-");
        var parentScript = temp.Combine("parent.ps1").Replace('\\', '/');
        var grandScript = temp.Combine("grand.ps1").Replace('\\', '/');
        var parentPidFile = temp.Combine("parent.pid").Replace('\\', '/');
        var grandPidFile = temp.Combine("grand.pid").Replace('\\', '/');

        File.WriteAllText(
            parentScript,
            $"$PID | Set-Content -LiteralPath '{parentPidFile}'\n" +
            $"Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File','{grandScript}') -WindowStyle Hidden\n" +
            "Start-Sleep -Seconds 30\n");
        File.WriteAllText(
            grandScript,
            $"$PID | Set-Content -LiteralPath '{grandPidFile}'\nStart-Sleep -Seconds 30\n");

        var command = $"powershell -NoProfile -ExecutionPolicy Bypass -File \"{parentScript}\"";
        var parentPid = 0;
        var grandPid = 0;
        try
        {
            var result = await runner.RunShellAsync(plan, command, temp.Root, CancellationToken.None, timeoutMs: 3000);

            Assert.True(result.TimedOut);
            Assert.True(File.Exists(parentPidFile), "Parent PID file was not written before timeout.");
            Assert.True(File.Exists(grandPidFile), "Grandchild PID file was not written before timeout.");
            parentPid = int.Parse(File.ReadAllText(parentPidFile).Trim(), CultureInfo.InvariantCulture);
            grandPid = int.Parse(File.ReadAllText(grandPidFile).Trim(), CultureInfo.InvariantCulture);

            Assert.True(
                await ProcessTestUtil.WaitUntilProcessGoneAsync(parentPid, TimeSpan.FromSeconds(2)),
                $"Parent process {parentPid} still alive after job termination.");
            Assert.True(
                await ProcessTestUtil.WaitUntilProcessGoneAsync(grandPid, TimeSpan.FromSeconds(2)),
                $"Grandchild process {grandPid} still alive after job termination.");
        }
        finally
        {
            foreach (var pid in new[] { parentPid, grandPid })
            {
                if (pid > 0 && ProcessTestUtil.IsProcessAlive(pid))
                {
                    try
                    {
                        using var process = Process.GetProcessById(pid);
                        process.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    [Fact]
    public async Task StartProcess_StreamsOutputAndKillTerminates()
    {
        var runner = new Win32JobProcessRunner();
        var cmd = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";

        await using var child = runner.StartProcess(
            cmd,
            new[] { "/d", "/s", "/c", "echo hi & ping -n 20 127.0.0.1 >nul" });

        Assert.True(child.ProcessId > 0);
        using var reader = new StreamReader(child.StandardOutput);
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("hi", line?.Trim());
        Assert.False(child.HasExited);

        child.Kill();
        await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(child.HasExited);
        Assert.NotNull(child.ExitCode);
    }

    [Fact]
    public async Task ChildProcess_DisposeAsync_KillsImmediatelyWithoutWaitingTwoSeconds()
    {
        var runner = new Win32JobProcessRunner();
        var cmd = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";

        var child = runner.StartProcess(cmd, new[] { "/d", "/s", "/c", "ping -n 30 127.0.0.1 >nul" });
        var pid = child.ProcessId;
        Assert.True(pid > 0);

        // Give the shell a moment to spawn ping so the job tree is non-trivial.
        await Task.Delay(100);
        Assert.False(child.HasExited);

        var stopwatch = Stopwatch.StartNew();
        await child.DisposeAsync();
        stopwatch.Stop();

        Assert.True(stopwatch.ElapsedMilliseconds < 500, $"DisposeAsync took {stopwatch.ElapsedMilliseconds}ms.");
        Assert.True(
            await ProcessTestUtil.WaitUntilProcessGoneAsync(pid, TimeSpan.FromSeconds(2)),
            $"Child process {pid} survived DisposeAsync.");
    }

    [Fact]
    public async Task RunShellAsync_DoesNotConsumeParentStdin()
    {
        var runner = new Win32JobProcessRunner();
        var plan = ShellResolver.Resolve(new ShellConfig { Kind = "powershell" });

        var stopwatch = Stopwatch.StartNew();
        var result = await runner.RunShellAsync(
            plan,
            "$null = [Console]::In.ReadToEnd(); Write-Output 'stdin-eof-ok'",
            null,
            CancellationToken.None,
            timeoutMs: 15000);
        stopwatch.Stop();

        Assert.False(result.TimedOut, "Child blocked on stdin instead of observing EOF.");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("stdin-eof-ok", result.Stdout);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Run took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task RunShellAsync_TimeoutDuringHeavyOutput_NoBuilderCorruption()
    {
        var runner = new Win32JobProcessRunner();
        var cmd = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
        var plan = new ShellPlan("cmd", cmd, ["/d", "/s", "/c"], 1000);

        var result = await runner.RunShellAsync(
            plan,
            "for /l %i in (1,1,200000) do @(echo stdout-%i & echo stderr-%i 1>&2)",
            null,
            CancellationToken.None,
            timeoutMs: 200);

        Assert.True(result.TimedOut);
        Assert.NotNull(result.Stdout);
        Assert.NotNull(result.Stderr);
        Assert.True(result.Stdout.Length + result.Stderr.Length > 0);
    }
}
