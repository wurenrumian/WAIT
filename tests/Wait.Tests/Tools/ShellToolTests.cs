using System.Diagnostics;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Tools.Builtin;
using Xunit;

namespace Wait.Tests.Tools;

[Collection("TimingSensitive")]
public sealed class ShellToolTests
{
    private static string SlowCommand()
    {
        var plan = Wait.Cli.Tools.Builtin.BuiltinTools.ResolveShell(new WaitConfig { Shell = new ShellConfig { Kind = "auto" } });
        return plan.Kind switch
        {
            "git-bash" or "bash" or "zsh" or "sh" => "sleep 10",
            "pwsh" or "powershell" => "Start-Sleep -Seconds 10",
            _ => "ping -n 20 127.0.0.1 >nul",
        };
    }

    private static string PrintCwdCommand()
    {
        var plan = Wait.Cli.Tools.Builtin.BuiltinTools.ResolveShell(new WaitConfig { Shell = new ShellConfig { Kind = "auto" } });
        return plan.Kind switch
        {
            "git-bash" or "bash" or "zsh" or "sh" => "pwd",
            "pwsh" or "powershell" => "(Get-Location).Path",
            _ => "cd",
        };
    }

    private static string StderrCommand()
    {
        var plan = Wait.Cli.Tools.Builtin.BuiltinTools.ResolveShell(new WaitConfig { Shell = new ShellConfig { Kind = "auto" } });
        return plan.Kind switch
        {
            "pwsh" or "powershell" => "[Console]::Error.WriteLine('oops')",
            _ => "echo oops 1>&2",
        };
    }

    [Fact]
    public async Task Shell_Echo_ReturnsStdoutAndSerializableRawOutput()
    {
        using var h = new ToolHarness();

        var result = await h.RunAsync("shell", h.Args(("command", "echo hello")));

        Assert.False(result.IsError);
        Assert.Equal("execute", result.Kind);
        Assert.Equal("shell: echo hello", result.Title);
        Assert.Contains("hello", result.Output);
        Assert.NotNull(result.RawOutput);

        var raw = JsonSerializer.Deserialize(result.RawOutput!.Value, BuiltinJsonContext.Default.ShellRawOutput);
        Assert.NotNull(raw);
        Assert.Equal(0, raw!.ExitCode);
        Assert.Contains("hello", raw.Stdout);
        Assert.Equal(string.Empty, raw.Stderr);
    }

    [Fact]
    public async Task Shell_NonZeroExit_IsErrorWithExitCode()
    {
        using var h = new ToolHarness();

        var result = await h.RunAsync("shell", h.Args(("command", "exit 3")));

        Assert.True(result.IsError);
        Assert.Contains("[exit code: 3]", result.Output);
        var raw = JsonSerializer.Deserialize(result.RawOutput!.Value, BuiltinJsonContext.Default.ShellRawOutput);
        Assert.Equal(3, raw!.ExitCode);
    }

    [Fact]
    public async Task Shell_Stderr_IsAppendedInMarkerSection()
    {
        using var h = new ToolHarness();

        var result = await h.RunAsync("shell", h.Args(("command", StderrCommand())));

        Assert.False(result.IsError);
        Assert.Contains("[stderr]", result.Output);
        Assert.Contains("oops", result.Output);
        var raw = JsonSerializer.Deserialize(result.RawOutput!.Value, BuiltinJsonContext.Default.ShellRawOutput);
        Assert.Contains("oops", raw!.Stderr);
    }

    [Fact]
    public async Task Shell_Timeout_IsErrorAndMarked()
    {
        using var h = new ToolHarness();
        var stopwatch = Stopwatch.StartNew();

        var result = await h.RunAsync("shell", h.Args(("command", SlowCommand()), ("timeout_ms", 150)));

        stopwatch.Stop();
        Assert.True(result.IsError);
        Assert.Contains("[timed out after 150ms]", result.Output);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5), $"Timeout took {stopwatch.Elapsed}.");
        var raw = JsonSerializer.Deserialize(result.RawOutput!.Value, BuiltinJsonContext.Default.ShellRawOutput);
        Assert.NotNull(raw);
    }

    [Fact]
    public async Task Shell_TimeoutArgument_NewNameMapsToMilliseconds()
    {
        using var h = new ToolHarness();
        var stopwatch = Stopwatch.StartNew();

        var result = await h.RunAsync("shell", h.Args(("command", SlowCommand()), ("timeout", 150)));

        stopwatch.Stop();
        Assert.True(result.IsError);
        Assert.Contains("[timed out after 150ms]", result.Output);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5), $"Timeout took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task Shell_DefaultTimeout_ComesFromShellConfig()
    {
        var config = new WaitConfig
        {
            Shell = new ShellConfig { Kind = "auto", TimeoutMs = 150 },
            ToolOutput = new ToolOutputConfig(),
            Images = new ImagesConfig(),
        };
        using var h = new ToolHarness(config);
        var stopwatch = Stopwatch.StartNew();

        var result = await h.RunAsync("shell", h.Args(("command", SlowCommand())));

        stopwatch.Stop();
        Assert.True(result.IsError);
        Assert.Contains("[timed out after 150ms]", result.Output);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5), $"Timeout took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task Shell_Workdir_RelativeAndAbsolute_AreUsedAsWorkingDirectory()
    {
        using var h = new ToolHarness();
        Directory.CreateDirectory(h.PathInCwd("sub-work"));

        var relative = await h.RunAsync("shell", h.Args(("command", PrintCwdCommand()), ("workdir", "sub-work")));
        Assert.False(relative.IsError, relative.Output);
        Assert.Contains("sub-work", relative.Output);

        var absoluteDir = Path.Combine(h.Cwd, "abs-work");
        Directory.CreateDirectory(absoluteDir);
        var absolute = await h.RunAsync("shell", h.Args(("command", PrintCwdCommand()), ("workdir", absoluteDir)));
        Assert.False(absolute.IsError, absolute.Output);
        Assert.Contains("abs-work", absolute.Output);
    }

    [Fact]
    public async Task Shell_WorkdirMissing_ReturnsError()
    {
        using var h = new ToolHarness();

        var result = await h.RunAsync("shell", h.Args(("command", "echo hi"), ("workdir", "missing-dir")));

        Assert.True(result.IsError);
        Assert.Contains("missing-dir", result.Output);
    }

    [Fact]
    public async Task Shell_Cancellation_IsErrorAndMarked()
    {
        using var h = new ToolHarness();
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(200);
        var stopwatch = Stopwatch.StartNew();

        var result = await h.RunAsync("shell", h.Args(("command", SlowCommand())), cts.Token);

        stopwatch.Stop();
        Assert.True(result.IsError);
        Assert.Contains("[cancelled]", result.Output);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5), $"Cancel took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task Shell_TitleTruncatesLongCommand()
    {
        using var h = new ToolHarness();
        var longCommand = "echo " + new string('x', 100);

        var result = await h.RunAsync("shell", h.Args(("command", longCommand)));

        Assert.False(result.IsError);
        Assert.NotNull(result.Title);
        Assert.Equal("shell: " + longCommand[..60], result.Title);
    }

    [Fact]
    public async Task Shell_BadArguments_ReturnErrors()
    {
        using var h = new ToolHarness();

        Assert.True((await h.RunAsync("shell", h.Args())).IsError);
        Assert.True((await h.RunAsync("shell", h.Args(("command", "echo hi"), ("timeout_ms", 0)))).IsError);
        Assert.True((await h.RunAsync("shell", h.Args(("command", "echo hi"), ("timeout", 0)))).IsError);
        Assert.True((await h.RunAsync("shell", h.Args(("command", "echo hi"), ("timeout", "fast")))).IsError);
        Assert.True((await h.RunAsync("shell", h.Args(("command", "echo hi"), ("workdir", 42)))).IsError);
        Assert.True((await h.RunAsync("shell", h.Args(("command", 42)))).IsError);
        Assert.True((await h.RunAsync("shell", JsonDocument.Parse("\"str\"").RootElement.Clone())).IsError);
    }

    [Fact]
    public void Shell_PermissionResourceIsCommand()
    {
        using var h = new ToolHarness();
        Assert.True(h.Registry.TryGet("shell", out var tool));
        Assert.Equal("shell", tool.PermissionAction);
        using var doc = JsonDocument.Parse("{\"command\":\"git status\"}");
        Assert.Equal("git status", tool.PermissionResource(doc.RootElement, h.Cwd));
    }
}
