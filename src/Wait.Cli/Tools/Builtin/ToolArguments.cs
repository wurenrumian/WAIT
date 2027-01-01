using System.Text.Json;

namespace Wait.Cli.Tools.Builtin;

internal static class ToolArguments
{
    public static bool IsObject(JsonElement arguments) => arguments.ValueKind == JsonValueKind.Object;

    public static ToolResult Error(string message, string? kind = null) => new(message, IsError: true, Kind: kind);

    public static bool TryGetRequiredString(JsonElement args, string name, out string value, out string error)
    {
        value = string.Empty;
        error = string.Empty;
        if (!args.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            error = $"Missing required argument '{name}'.";
            return false;
        }

        if (prop.ValueKind != JsonValueKind.String)
        {
            error = $"Argument '{name}' must be a string.";
            return false;
        }

        var text = prop.GetString();
        if (text is null)
        {
            error = $"Argument '{name}' must be a string.";
            return false;
        }

        value = text;
        return true;
    }

    public static bool HasNonNullProperty(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object &&
        args.TryGetProperty(name, out var prop) &&
        prop.ValueKind != JsonValueKind.Null;

    /// <summary>Optional string argument with a legacy alias; the new name wins when both are present.</summary>
    public static bool TryGetOptionalStringAlias(
        JsonElement args,
        string name,
        string? legacyName,
        out string? value,
        out string error)
    {
        if (HasNonNullProperty(args, name))
        {
            return TryGetOptionalString(args, name, out value, out error);
        }

        if (legacyName is not null && HasNonNullProperty(args, legacyName))
        {
            return TryGetOptionalString(args, legacyName, out value, out error);
        }

        value = null;
        error = string.Empty;
        return true;
    }

    public static bool TryGetRequiredStringAlias(
        JsonElement args,
        string name,
        string? legacyName,
        out string value,
        out string error)
    {
        if (!TryGetOptionalStringAlias(args, name, legacyName, out var optional, out error))
        {
            value = string.Empty;
            return false;
        }

        if (optional is null)
        {
            value = string.Empty;
            error = $"Missing required argument '{name}'.";
            return false;
        }

        value = optional;
        return true;
    }

    public static bool TryGetOptionalBoolAlias(
        JsonElement args,
        string name,
        string? legacyName,
        out bool? value,
        out string error)
    {
        if (HasNonNullProperty(args, name))
        {
            return TryGetOptionalBool(args, name, out value, out error);
        }

        if (legacyName is not null && HasNonNullProperty(args, legacyName))
        {
            return TryGetOptionalBool(args, legacyName, out value, out error);
        }

        value = null;
        error = string.Empty;
        return true;
    }

    public static bool TryGetOptionalIntAlias(
        JsonElement args,
        string name,
        string? legacyName,
        out int? value,
        out string error)
    {
        if (HasNonNullProperty(args, name))
        {
            return TryGetOptionalInt(args, name, out value, out error);
        }

        if (legacyName is not null && HasNonNullProperty(args, legacyName))
        {
            return TryGetOptionalInt(args, legacyName, out value, out error);
        }

        value = null;
        error = string.Empty;
        return true;
    }

    public static bool TryGetOptionalString(JsonElement args, string name, out string? value, out string error)
    {
        value = null;
        error = string.Empty;
        if (!args.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.String)
        {
            error = $"Argument '{name}' must be a string.";
            return false;
        }

        value = prop.GetString();
        return true;
    }

    public static bool TryGetOptionalInt(JsonElement args, string name, out int? value, out string error)
    {
        value = null;
        error = string.Empty;
        if (!args.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var number))
        {
            error = $"Argument '{name}' must be an integer.";
            return false;
        }

        value = number;
        return true;
    }

    public static bool TryGetOptionalBool(JsonElement args, string name, out bool? value, out string error)
    {
        value = null;
        error = string.Empty;
        if (!args.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        if (prop.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }

        error = $"Argument '{name}' must be a boolean.";
        return false;
    }

    public static bool TryResolvePath(string cwd, string path, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrEmpty(path))
        {
            error = "Path must not be empty.";
            return false;
        }

        if (path.Contains('\0'))
        {
            error = "Invalid path: contains a NUL character.";
            return false;
        }

        if (ContainsReservedDeviceName(path))
        {
            error = $"Invalid path '{path}': reserved device name.";
            return false;
        }

        try
        {
            // Path.GetFullPath(path, basePath) correctly resolves drive-relative paths
            // (e.g. "\foo" on Windows) against the provided cwd drive instead of the process drive.
            fullPath = Path.GetFullPath(path, cwd);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid path '{path}': {ex.Message}";
            return false;
        }
    }

    private static bool ContainsReservedDeviceName(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            var trimmed = segment.TrimEnd(' ', '.');
            var dot = trimmed.IndexOf('.');
            var stem = (dot >= 0 ? trimmed[..dot] : trimmed).Trim();
            if (stem.Length == 0)
            {
                continue;
            }

            if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                (stem.Length == 4 &&
                 (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                  stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                 stem[3] >= '1' && stem[3] <= '9'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Resolves an optional <c>path</c> argument against the tool cwd (blank means cwd).</summary>
    public static bool TryResolveSearchRoot(string cwd, string? rawPath, out string root, out string error)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            root = cwd;
            error = string.Empty;
            return true;
        }

        return TryResolvePath(cwd, rawPath, out root, out error);
    }

    public static string TryReadString(JsonElement args, string name)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

}
