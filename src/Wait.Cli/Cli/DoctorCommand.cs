using System.Diagnostics;
using Wait.Cli.Config;

namespace Wait.Cli.Cli;

public static class DoctorCommand
{
    public static int Run(TextWriter output)
    {
        var (shellKind, shellPath) = DetectAutoShell();
        var compat = OmpCompatReader.Load();

        output.WriteLine($"os: {Environment.OSVersion}");
        output.WriteLine($"arch: {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
        output.WriteLine($"shell_auto: {shellKind} ({shellPath})");
        output.WriteLine($"omp_compat_dir: {compat.AgentDir ?? "(none)"}");
        output.WriteLine($"omp_compat_models: {compat.Models.Count}");
        output.WriteLine($"omp_compat_default_model: {compat.DefaultModelId ?? "(none)"}");
        output.WriteLine($"omp_compat_mcp_servers: {compat.McpServers.Count}");
        return 0;
    }

    public static (string Kind, string Path) DetectAutoShell()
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

    private static bool IsMsysGitBash(string path)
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

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (proc is null)
            {
                return false;
            }

            var firstLine = proc.StandardOutput.ReadLine() ?? string.Empty;
            proc.WaitForExit(1500);
            return firstLine.Contains("msys", StringComparison.OrdinalIgnoreCase) ||
                   firstLine.Contains("cygwin", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
