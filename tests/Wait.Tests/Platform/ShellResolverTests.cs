using Wait.Cli.Cli;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Xunit;

namespace Wait.Tests.Platform;

public sealed class ShellResolverTests
{
    [Fact]
    public void Resolve_Cmd_UsesDefaultsAndComspec()
    {
        if (!OperatingSystem.IsWindows()) return;
        var plan = ShellResolver.Resolve(new ShellConfig { Kind = "cmd", TimeoutMs = 5000 });

        Assert.Equal("cmd", plan.Kind);
        Assert.EndsWith("cmd.exe", plan.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new[] { "/d", "/s", "/c" }, plan.PrefixArgs);
        Assert.Equal(5000, plan.TimeoutMs);
    }

    [Fact]
    public void Resolve_Cmd_HonorsExplicitPathAndArgs()
    {
        if (!OperatingSystem.IsWindows()) return;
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
        if (!OperatingSystem.IsWindows()) return;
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
        if (!OperatingSystem.IsWindows()) return;
        var plan = ShellResolver.Resolve(new ShellConfig { Kind = "git-bash", Path = @"C:\fake\bash.exe" });

        Assert.Equal("git-bash", plan.Kind);
        Assert.Equal(@"C:\fake\bash.exe", plan.FileName);
        Assert.Equal(new[] { "-c" }, plan.PrefixArgs);
        Assert.NotNull(plan.Environment);
        Assert.Equal("1", plan.Environment!["MSYS_NO_PATHCONV"]);
    }

    [Fact]
    public void Resolve_Auto_MatchesDetectedShell()
    {
        var plan = ShellResolver.Resolve(new ShellConfig { Kind = "auto" });
        var (detectedKind, detectedPath) = ShellResolver.DetectAutoShell();

        Assert.Equal(detectedKind, plan.Kind);
        Assert.Equal(detectedPath, plan.FileName);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains(plan.Kind, new[] { "pwsh", "git-bash", "powershell", "cmd" });
        }
        else
        {
            Assert.Contains(plan.Kind, new[] { "bash", "zsh", "sh", "pwsh" });
        }
    }

    [Fact]
    public void DetectAutoShellCore_PrefersGitBashOverPowerShell()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-auto-" + Guid.NewGuid().ToString("N"));
        try
        {
            var psDir = Directory.CreateDirectory(Path.Combine(root, "ps")).FullName;
            var ps = Path.Combine(psDir, "powershell.exe");
            File.WriteAllText(ps, string.Empty);
            string? probedGit = null;

            var (kind, path) = ShellResolver.DetectAutoShellCore(
                new[] { psDir },
                programFiles: null,
                comspec: null,
                windowsDir: null,
                isGitBash: candidate => RecordAndMatch(candidate, ref probedGit));

            Assert.Equal("git-bash", kind);
            Assert.Equal(probedGit, path);
            Assert.EndsWith("bash.exe", path, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void DetectAutoShellCore_PwshBeatsGitBash()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-auto-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pwshDir = Directory.CreateDirectory(Path.Combine(root, "pwsh")).FullName;
            var pwsh = Path.Combine(pwshDir, "pwsh.exe");
            File.WriteAllText(pwsh, string.Empty);

            var (kind, path) = ShellResolver.DetectAutoShellCore(
                new[] { pwshDir },
                programFiles: null,
                comspec: null,
                windowsDir: null,
                isGitBash: static _ => true);

            Assert.Equal("pwsh", kind);
            Assert.Equal(pwsh, path);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void DetectAutoShellCore_PrefersPwshOnPathOverPowerShell()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-auto-" + Guid.NewGuid().ToString("N"));
        try
        {
            var psDir = Directory.CreateDirectory(Path.Combine(root, "ps")).FullName;
            var pwshDir = Directory.CreateDirectory(Path.Combine(root, "pwsh")).FullName;
            var ps = Path.Combine(psDir, "powershell.exe");
            var pwsh = Path.Combine(pwshDir, "pwsh.exe");
            File.WriteAllText(ps, string.Empty);
            File.WriteAllText(pwsh, string.Empty);

            var (kind, path) = ShellResolver.DetectAutoShellCore(new[] { psDir, pwshDir }, null, @"C:\Windows\System32\cmd.exe", null, static _ => false);

            Assert.Equal("pwsh", kind);
            Assert.Equal(pwsh, path);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void DetectAutoShellCore_FallsBackToInstalledPwshUnderProgramFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-auto-" + Guid.NewGuid().ToString("N"));
        try
        {
            var psDir = Directory.CreateDirectory(Path.Combine(root, "ps")).FullName;
            var profileDir = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
            var installed = Path.Combine(profileDir, "PowerShell", "7", "pwsh.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
            File.WriteAllText(Path.Combine(psDir, "powershell.exe"), string.Empty);
            File.WriteAllText(installed, string.Empty);

            var (kind, path) = ShellResolver.DetectAutoShellCore(new[] { psDir }, profileDir, null, null, static _ => false);

            Assert.Equal("pwsh", kind);
            Assert.Equal(installed, path);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void DetectAutoShellCore_UsesPowerShellWhenPwshMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-auto-" + Guid.NewGuid().ToString("N"));
        try
        {
            var psDir = Directory.CreateDirectory(Path.Combine(root, "ps")).FullName;
            var ps = Path.Combine(psDir, "powershell.exe");
            File.WriteAllText(ps, string.Empty);

            var (kind, path) = ShellResolver.DetectAutoShellCore(new[] { psDir }, null, null, null, static _ => false);

            Assert.Equal("powershell", kind);
            Assert.Equal(ps, path);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void DetectAutoShellCore_FallsBackToCmdWithoutPowerShell()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-auto-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var comspec = @"C:\Windows\System32\cmd.exe";
            var (kind, path) = ShellResolver.DetectAutoShellCore(new[] { root }, Path.Combine(root, "empty-profile"), comspec, Path.Combine(root, "nowhere"), static _ => false);

            Assert.Equal("cmd", kind);
            Assert.Equal(comspec, path);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static bool RecordAndMatch(string candidate, ref string? matched)
    {
        matched ??= candidate;
        return true;
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void DetectAutoShell_IsCachedAndConsistentWithResolve()
    {
        var first = ShellResolver.DetectAutoShell();
        var second = ShellResolver.DetectAutoShell();

        Assert.Equal(first, second);
        Assert.Equal(first, DoctorCommand.DetectAutoShell());
        Assert.False(string.IsNullOrWhiteSpace(first.Path));

        var plan = ShellResolver.Resolve(new ShellConfig { Kind = "auto" });
        Assert.Equal(first.Kind, plan.Kind);
        Assert.Equal(first.Path, plan.FileName);
    }

    [Fact]
    public void IsMsysGitBash_RejectsMissingFileSystem32LauncherAndNonMsysExe()
    {
        Assert.False(ShellResolver.IsMsysGitBash(Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N"), "bash.exe")));

        var system32Dir = Path.Combine(Path.GetTempPath(), "w8-msys-" + Guid.NewGuid().ToString("N"), "System32");
        Directory.CreateDirectory(system32Dir);
        try
        {
            var fakeWslBash = Path.Combine(system32Dir, "bash.exe");
            File.WriteAllText(fakeWslBash, "not an executable");
            Assert.False(ShellResolver.IsMsysGitBash(fakeWslBash));
        }
        finally
        {
            try
            {
                Directory.Delete(Path.GetDirectoryName(system32Dir)!, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        var cmd = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
        if (File.Exists(cmd))
        {
            Assert.False(ShellResolver.IsMsysGitBash(cmd));
        }
    }

    [Fact]
    public void DetectAutoShellUnixCore_PrefersPosixEnvShell_SkipsFish_FallsBackToBashZshSh()
    {
        var existing = new HashSet<string>(StringComparer.Ordinal)
        {
            "/bin/zsh",
            "/bin/bash",
            "/usr/bin/fish",
        };

        var fromZshEnv = ShellResolver.DetectAutoShellUnixCore(["/usr/bin"], "/bin/zsh", existing.Contains);
        Assert.Equal(("zsh", "/bin/zsh"), fromZshEnv);

        // Non-POSIX interactive shell like fish should be skipped for LLM shell compatibility.
        var fromFishEnv = ShellResolver.DetectAutoShellUnixCore(["/usr/bin"], "/usr/bin/fish", existing.Contains);
        Assert.Equal(("bash", "/bin/bash"), fromFishEnv);

        var onlyZsh = new HashSet<string>(StringComparer.Ordinal) { "/bin/zsh" };
        var fallbackZsh = ShellResolver.DetectAutoShellUnixCore([], null, onlyZsh.Contains);
        Assert.Equal(("zsh", "/bin/zsh"), fallbackZsh);

        var fallbackSh = ShellResolver.DetectAutoShellUnixCore([], null, static _ => false);
        Assert.Equal(("sh", "/bin/sh"), fallbackSh);
    }

    [Fact]
    public void Resolve_Unix_SupportsBashZshShAndCustom()
    {
        if (OperatingSystem.IsWindows()) return;

        var sh = ShellResolver.Resolve(new ShellConfig { Kind = "sh", TimeoutMs = 4321 });
        Assert.Equal("sh", sh.Kind);
        Assert.Equal("/bin/sh", sh.FileName);
        Assert.Equal(new[] { "-c" }, sh.PrefixArgs);
        Assert.Equal(4321, sh.TimeoutMs);

        var bash = ShellResolver.Resolve(new ShellConfig { Kind = "bash", Path = "/custom/bash" });
        Assert.Equal("bash", bash.Kind);
        Assert.Equal("/custom/bash", bash.FileName);
        Assert.Equal(new[] { "-c" }, bash.PrefixArgs);

        var custom = ShellResolver.Resolve(new ShellConfig { Kind = "/usr/bin/fish" });
        Assert.Equal("custom", custom.Kind);
        Assert.Equal("/usr/bin/fish", custom.FileName);
        Assert.Equal(new[] { "-c" }, custom.PrefixArgs);
    }
}
