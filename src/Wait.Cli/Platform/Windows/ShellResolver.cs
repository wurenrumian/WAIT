using System.Diagnostics;
using Wait.Cli.Config;

namespace Wait.Cli.Platform.Windows;

/// <summary>
/// Resolves configured shell settings into a concrete executable + prefix argv + environment.
/// Auto-detection runs once per process and is shared by <c>w8 doctor</c> and the shell tool.
/// </summary>
public static class ShellResolver
{
    private static readonly Lazy<(string Kind, string Path)> AutoShell = new(
        DetectAutoShellCore,
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Process-wide cached auto shell detection (<c>git-bash</c> when installed, else <c>cmd</c>).</summary>
    public static (string Kind, string Path) DetectAutoShell() => AutoShell.Value;

    /// <summary>Returns true only for a real MSYS/Cygwin bash (excludes the WSL launcher under System32).</summary>
    public static bool IsMsysGitBash(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        // Explicitly exclude WSL launcher under System32.
        if (path.Contains(@"\System32\bash.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Process? proc = null;
        try
        {
            proc = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (proc is null)
            {
                return false;
            }

            var readTask = proc.StandardOutput.ReadLineAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            string firstLine;
            try
            {
                firstLine = readTask.WaitAsync(timeout.Token).GetAwaiter().GetResult() ?? string.Empty;
            }
            catch (OperationCanceledException)
            {
                _ = readTask.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Process may have exited concurrently.
                }

                return false;
            }

            return firstLine.Contains("msys", StringComparison.OrdinalIgnoreCase) ||
                   firstLine.Contains("cygwin", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.WaitForExit(200);
                    }
                }
                catch
                {
                }

                proc.Dispose();
            }
        }
    }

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
                var (detectedKind, detectedPath) = DetectAutoShell();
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

    private static (string Kind, string Path) DetectAutoShellCore()
    {
        if (!OperatingSystem.IsWindows())
        {
            return ("sh", "/bin/sh");
        }

        var candidates = new[]
        {
            @"C:\Program Files\Git\bin\bash.exe",
            @"C:\Program Files\Git\usr\bin\bash.exe",
            @"C:\Program Files (x86)\Git\bin\bash.exe",
        };

        foreach (var candidate in candidates)
        {
            if (IsMsysGitBash(candidate))
            {
                return ("git-bash", candidate);
            }
        }

        var comspec = Environment.GetEnvironmentVariable("ComSpec");
        if (string.IsNullOrWhiteSpace(comspec))
        {
            comspec = @"C:\Windows\System32\cmd.exe";
        }

        return ("cmd", comspec);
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
        var (kind, path) = DetectAutoShell();
        if (string.Equals(kind, "git-bash", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
        {
            return path;
        }

        throw new InvalidOperationException("Git Bash was not found. Set shell.path explicitly.");
    }
}
