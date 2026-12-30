using Wait.Cli.Cli;
using Wait.Cli.Config;
using Wait.Cli.Platform.Windows;
using Xunit;

namespace Wait.Tests.Platform;

public sealed class ShellResolverTests
{
    [Fact]
    public void Resolve_Cmd_UsesDefaultsAndComspec()
    {
        var plan = ShellResolver.Resolve(new ShellConfig { Kind = "cmd", TimeoutMs = 5000 });

        Assert.Equal("cmd", plan.Kind);
        Assert.EndsWith("cmd.exe", plan.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new[] { "/d", "/s", "/c" }, plan.PrefixArgs);
        Assert.Equal(5000, plan.TimeoutMs);
    }

    [Fact]
    public void Resolve_Cmd_HonorsExplicitPathAndArgs()
    {
        var plan = ShellResolver.Resolve(new ShellConfig
        {
            Kind = "cmd",
            Path = @"C:\custom\cmd.exe",
            Args = new List<string> { "/c" },
            TimeoutMs = 1234,
        });

        Assert.Equal(@"C:\custom\cmd.exe", plan.FileName);
        Assert.Equal(new[] { "/c" }, plan.PrefixArgs);
        Assert.Equal(1234, plan.TimeoutMs);
    }

    [Fact]
    public void Resolve_PowerShellAndPwsh()
    {
        var ps = ShellResolver.Resolve(new ShellConfig { Kind = "powershell" });
        Assert.Equal("powershell", ps.Kind);
        Assert.Equal("powershell.exe", ps.FileName);
        Assert.Equal(new[] { "-NoProfile", "-NonInteractive", "-Command" }, ps.PrefixArgs);
        Assert.Equal(120000, ps.TimeoutMs);

        var pwsh = ShellResolver.Resolve(new ShellConfig { Kind = "pwsh" });
        Assert.Equal("pwsh", pwsh.Kind);
        Assert.Equal("pwsh.exe", pwsh.FileName);
        Assert.Equal(new[] { "-NoProfile", "-NonInteractive", "-Command" }, pwsh.PrefixArgs);
    }

    [Fact]
    public void Resolve_ExplicitPathKind_UsesDefaultDashC()
    {
        var plan = ShellResolver.Resolve(new ShellConfig { Kind = @"C:\tools\mysh.exe" });

        Assert.Equal("custom", plan.Kind);
        Assert.Equal(@"C:\tools\mysh.exe", plan.FileName);
        Assert.Equal(new[] { "-c" }, plan.PrefixArgs);
    }

    [Fact]
    public void Resolve_ExplicitPathKind_HonorsConfiguredArgs()
    {
        var plan = ShellResolver.Resolve(new ShellConfig
        {
            Kind = "custom-shell",
            Path = @"C:\tools\mysh.exe",
            Args = new List<string> { "-e" },
        });

        Assert.Equal(@"C:\tools\mysh.exe", plan.FileName);
        Assert.Equal(new[] { "-e" }, plan.PrefixArgs);
    }

    [Fact]
    public void Resolve_Auto_ReturnsDetectedShell()
    {
        var plan = ShellResolver.Resolve(new ShellConfig { Kind = "auto" });
        var (detectedKind, detectedPath) = DoctorCommand.DetectAutoShell();

        Assert.Equal(detectedKind, plan.Kind);
        Assert.Equal(detectedPath, plan.FileName);
        Assert.NotEmpty(plan.PrefixArgs);
        Assert.Equal(120000, plan.TimeoutMs);
    }

    [Fact]
    public void Resolve_GitBash_SetsMsysEnvironment()
    {
        var plan = ShellResolver.Resolve(new ShellConfig { Kind = "git-bash", Path = @"C:\fake\bash.exe" });

        Assert.Equal("git-bash", plan.Kind);
        Assert.Equal(@"C:\fake\bash.exe", plan.FileName);
        Assert.Equal(new[] { "-c" }, plan.PrefixArgs);
        Assert.NotNull(plan.Environment);
        Assert.Equal("1", plan.Environment!["MSYS_NO_PATHCONV"]);
    }

    [Fact]
    public void Resolve_GitBashAutoDetected_WhenInstalled()
    {
        var (kind, _) = DoctorCommand.DetectAutoShell();
        if (!string.Equals(kind, "git-bash", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var plan = ShellResolver.Resolve(new ShellConfig { Kind = "git-bash" });

        Assert.Equal("git-bash", plan.Kind);
        Assert.True(File.Exists(plan.FileName));
        Assert.Equal(new[] { "-c" }, plan.PrefixArgs);
    }
}
