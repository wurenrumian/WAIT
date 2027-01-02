using System.Reflection;

namespace Wait.Cli;

/// <summary>Protocol-neutral product version derived from assembly informational metadata.</summary>
public static class WaitVersion
{
    public static string Current { get; } = ResolveAssemblyVersion();

    private static string ResolveAssemblyVersion()
    {
        var raw = typeof(WaitVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "1.0.0";
        }

        var plus = raw.IndexOf('+');
        var trimmed = plus >= 0 ? raw[..plus] : raw;
        return string.IsNullOrWhiteSpace(trimmed) ? "1.0.0" : trimmed.Trim();
    }
}
