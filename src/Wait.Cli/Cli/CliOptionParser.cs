namespace Wait.Cli.Cli;

/// <summary>
/// Lightweight AOT-safe CLI option parser shared by all commands: supports <c>--opt value</c>,
/// <c>--opt=value</c>, <c>--</c> option termination and <c>-h/--help</c>.
/// </summary>
public static class CliOptionParser
{
    public static bool IsHelp(string arg) => arg is "-h" or "--help";

    public static bool IsTerminator(string arg) => arg == "--";

    /// <summary>Splits <c>--name=value</c> into its option name and inline value.</summary>
    public static bool TrySplitInline(string arg, out string name, out string value)
    {
        if (arg.Length > 3 && arg.StartsWith("--", StringComparison.Ordinal))
        {
            var equals = arg.IndexOf('=', 2);
            if (equals > 2)
            {
                name = arg[..equals];
                value = arg[(equals + 1)..];
                return true;
            }
        }

        name = arg;
        value = string.Empty;
        return false;
    }

    /// <summary>
    /// If <paramref name="args"/> at <paramref name="index"/> matches <paramref name="option"/>
    /// (exact or <c>--option=value</c>), consumes its value and returns true. A missing or empty
    /// value yields true with a null <paramref name="value"/> so callers can emit one error.
    /// </summary>
    public static bool TryConsumeValue(string[] args, ref int index, string option, out string? value)
    {
        var current = args[index];
        if (current.Equals(option, StringComparison.Ordinal))
        {
            if (index + 1 < args.Length)
            {
                value = args[++index];
                if (value.Length == 0)
                {
                    value = null;
                }

                return true;
            }

            value = null;
            return true;
        }

        var prefix = option + "=";
        if (current.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = current[prefix.Length..];
            if (value.Length == 0)
            {
                value = null;
            }

            return true;
        }

        value = null;
        return false;
    }

    /// <summary>
    /// Expands <c>--name=value</c> tokens into <c>--name value</c> for the given option names
    /// (all long options when <paramref name="options"/> is null) up to a <c>--</c> terminator.
    /// </summary>
    public static string[] ExpandInlineValues(string[] args, IReadOnlySet<string>? options = null)
    {
        var expanded = new List<string>(args.Length);
        var optionsEnded = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!optionsEnded && IsTerminator(arg))
            {
                optionsEnded = true;
                expanded.Add(arg);
                continue;
            }

            if (!optionsEnded && TrySplitInline(arg, out var name, out var value) &&
                (options is null || options.Contains(name)))
            {
                expanded.Add(name);
                expanded.Add(value);
                continue;
            }

            expanded.Add(arg);
        }

        return expanded.ToArray();
    }
}
