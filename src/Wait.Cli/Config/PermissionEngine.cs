using System.Text.RegularExpressions;

namespace Wait.Cli.Config;

public enum PermissionEffect
{
    Allow,
    Ask,
    Deny,
}

public sealed record PermissionRule(
    string Action,
    string Resource,
    PermissionEffect Effect);

/// <summary>
/// OpenCode v2 permission evaluator.
/// Rules are ordered low priority -> high priority and evaluated with last-match-wins
/// (scan from the end, first match wins). Wildcards are whole-value: '*' matches any run of
/// characters (including '/'), '?' matches one character. No match yields Ask.
/// </summary>
public sealed partial class PermissionEngine
{
    /// <summary>Built-in base policy injected at the lowest priority before user rules.</summary>
    public static readonly IReadOnlyList<PermissionRule> BasePolicy =
    [
        new PermissionRule("*", "*", PermissionEffect.Allow),
        new PermissionRule("read", "*.env", PermissionEffect.Ask),
        new PermissionRule("read", "*.env.*", PermissionEffect.Ask),
        new PermissionRule("read", "*.env.example", PermissionEffect.Allow),
    ];

    private readonly PermissionRule[] _rules;
    private readonly string? _home;

    public PermissionEngine(IReadOnlyList<PermissionRule> orderedRulesLowToHigh, string? home = null)
    {
        ArgumentNullException.ThrowIfNull(orderedRulesLowToHigh);
        _home = string.IsNullOrEmpty(home)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : home;

        _rules = new PermissionRule[orderedRulesLowToHigh.Count];
        for (var i = 0; i < orderedRulesLowToHigh.Count; i++)
        {
            var rule = orderedRulesLowToHigh[i];
            _rules[i] = new PermissionRule(
                NormalizeSlashes(rule.Action),
                ExpandHome(rule.Action, rule.Resource, _home),
                rule.Effect);
        }
    }

    /// <summary>Normalized rules in evaluation order (low -> high priority).</summary>
    public IReadOnlyList<PermissionRule> Rules => _rules;

    /// <summary>Joins layers low -> high priority (later layers override earlier ones).</summary>
    public static PermissionEngine FromLayers(params IReadOnlyList<PermissionRule>?[] layersLowToHigh)
    {
        var merged = new List<PermissionRule>();
        foreach (var layer in layersLowToHigh)
        {
            if (layer is not null)
            {
                merged.AddRange(layer);
            }
        }

        return new PermissionEngine(merged);
    }

    /// <summary>
    /// Validates a virtual session overflow log URI (local://N.log).
    /// Rejects any path traversal, subdirectories, or non-numeric log names.
    /// </summary>
    public static bool TryParseSafeLocalLog(string resource, out int logNumber)
    {
        logNumber = 0;
        var match = SafeLocalLogRegex().Match(resource);
        if (!match.Success)
        {
            return false;
        }

        return int.TryParse(match.Groups[1].ValueSpan, out logNumber) && logNumber >= 0;
    }

    /// <summary>Validates a skill://&lt;name&gt; resource URI (no path separators or traversal).</summary>
    public static bool TryParseSafeSkillUri(string? resource, out string name)
    {
        name = string.Empty;
        const string prefix = "skill://";
        if (string.IsNullOrEmpty(resource) || !resource.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var raw = resource[prefix.Length..];
        if (raw.Length == 0 || raw.Contains('/') || raw.Contains('\\') || raw.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var c in raw)
        {
            if (char.IsControl(c))
            {
                return false;
            }
        }

        name = raw;
        return true;
    }

    public PermissionEffect Evaluate(string action, string resource)
    {
        action ??= string.Empty;
        resource ??= string.Empty;

        // Built-in sandbox exemption for current session's overflow logs.
        if (action.Equals("read", StringComparison.OrdinalIgnoreCase) &&
            resource.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseSafeLocalLog(resource, out _)
                ? PermissionEffect.Allow
                : PermissionEffect.Deny;
        }

        // skill:// resource reads are resolved from discovered skills only.
        if (action.Equals("read", StringComparison.OrdinalIgnoreCase) &&
            resource.StartsWith("skill://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseSafeSkillUri(resource, out _)
                ? PermissionEffect.Allow
                : PermissionEffect.Deny;
        }

        var normalizedAction = NormalizeSlashes(action);
        var normalizedResource = NormalizeSlashes(resource);
        var ignoreCase = OperatingSystem.IsWindows();

        // last-match-wins: scan from the highest priority rule down.
        for (var i = _rules.Length - 1; i >= 0; i--)
        {
            var rule = _rules[i];
            if (!ActionMatches(rule.Action, normalizedAction, ignoreCase))
            {
                continue;
            }

            if (ResourceMatches(normalizedAction, rule.Resource, normalizedResource, ignoreCase))
            {
                return rule.Effect;
            }
        }

        // Fail-safe default when no rule matches.
        return PermissionEffect.Ask;
    }

    /// <summary>
    /// Evaluates multiple resources for one action: any deny wins, otherwise any ask wins,
    /// otherwise allow (an empty resource set evaluates to allow).
    /// </summary>
    public PermissionEffect EvaluateMany(string action, IEnumerable<string> resources)
    {
        ArgumentNullException.ThrowIfNull(resources);

        var result = PermissionEffect.Allow;
        foreach (var resource in resources)
        {
            var effect = Evaluate(action, resource);
            if (effect == PermissionEffect.Deny)
            {
                return PermissionEffect.Deny;
            }

            if (effect == PermissionEffect.Ask)
            {
                result = PermissionEffect.Ask;
            }
        }

        return result;
    }

    /// <summary>
    /// OpenCode external_directory helper for callers before read/edit.
    /// Paths inside the cwd (or worktree root) are never external and return Allow.
    /// External paths are evaluated against the "external_directory" action (base policy allows).
    /// </summary>
    public PermissionEffect CheckExternalDirectory(string path, string cwd, string? worktreeRoot = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return PermissionEffect.Ask;
        }

        if (path.StartsWith("local://", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("skill://", StringComparison.OrdinalIgnoreCase))
        {
            return PermissionEffect.Allow;
        }

        var ignoreCase = OperatingSystem.IsWindows();
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullPath = ResolveFullPath(path, cwd);
        if (IsInside(fullPath, cwd, comparison) ||
            (!string.IsNullOrWhiteSpace(worktreeRoot) && IsInside(fullPath, worktreeRoot, comparison)))
        {
            return PermissionEffect.Allow;
        }

        return Evaluate("external_directory", fullPath);
    }

    /// <summary>
    /// Whole-value wildcard matcher: '*' matches any characters (including '/'),
    /// '?' matches exactly one character, everything else is literal.
    /// </summary>
    public static bool WildcardMatch(string pattern, string text, bool ignoreCase = false)
    {
        pattern ??= string.Empty;
        text ??= string.Empty;

        var pi = 0;
        var ti = 0;
        var starIndex = -1;
        var starMatch = 0;

        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || CharsEqual(pattern[pi], text[ti], ignoreCase)))
            {
                pi++;
                ti++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                starIndex = pi++;
                starMatch = ti;
            }
            else if (starIndex >= 0)
            {
                pi = starIndex + 1;
                ti = ++starMatch;
            }
            else
            {
                return false;
            }
        }

        while (pi < pattern.Length && pattern[pi] == '*')
        {
            pi++;
        }

        return pi == pattern.Length;
    }

    /// <summary>
    /// Expands a leading ~, ~/, $HOME or $HOME/ to the user home for path-like actions
    /// (read, edit, external_directory) and normalizes backslashes to '/'.
    /// </summary>
    public static string ExpandHome(string action, string resource, string? home)
    {
        var normalizedAction = NormalizeSlashes(action ?? string.Empty);
        var normalized = NormalizeSlashes(resource ?? string.Empty);
        if (string.IsNullOrEmpty(home) || !IsHomeExpandableAction(normalizedAction))
        {
            return normalized;
        }

        var normalizedHome = NormalizeSlashes(home).TrimEnd('/');
        if (normalizedHome.Length == 0)
        {
            return normalized;
        }

        if (normalized == "~")
        {
            return normalizedHome;
        }

        if (normalized.StartsWith("~/", StringComparison.Ordinal))
        {
            return normalizedHome + normalized[1..];
        }

        if (normalized == "$HOME")
        {
            return normalizedHome;
        }

        if (normalized.StartsWith("$HOME/", StringComparison.Ordinal))
        {
            return normalizedHome + normalized[5..];
        }

        return normalized;
    }

    private static bool ActionMatches(string ruleAction, string action, bool ignoreCase)
    {
        return WildcardMatch(NormalizeSlashes(ruleAction), NormalizeSlashes(action), ignoreCase);
    }

    private static bool ResourceMatches(string action, string pattern, string resource, bool ignoreCase)
    {
        var normalizedPattern = NormalizeSlashes(pattern);
        if (WildcardMatch(normalizedPattern, resource, ignoreCase))
        {
            return true;
        }

        // OpenCode shell trailing " *": "git status *" also matches the bare command "git status".
        if (IsAction(action, "shell") &&
            normalizedPattern.Length > 2 &&
            normalizedPattern.EndsWith(" *", StringComparison.Ordinal))
        {
            return string.Equals(resource, normalizedPattern[..^2], ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsHomeExpandableAction(string action)
    {
        return IsAction(action, "read") || IsAction(action, "edit") || IsAction(action, "external_directory");
    }

    private static bool IsAction(string left, string right)
    {
        return string.Equals(NormalizeSlashes(left), right, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeSlashes(string value)
    {
        return value.Contains('\\') ? value.Replace('\\', '/') : value;
    }

    private static bool CharsEqual(char a, char b, bool ignoreCase)
    {
        if (a == b)
        {
            return true;
        }

        return ignoreCase && char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
    }

    private static string ResolveFullPath(string path, string? baseDirectory)
    {
        try
        {
            if (Path.IsPathRooted(path))
            {
                return Path.GetFullPath(path);
            }

            if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                return Path.GetFullPath(Path.Combine(baseDirectory, path));
            }

            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private static bool IsInside(string fullPath, string? root, StringComparison comparison)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        var resolvedRoot = ResolveFullPath(root!, null);
        var normalizedPath = NormalizeSlashes(fullPath).TrimEnd('/');
        var normalizedRoot = NormalizeSlashes(resolvedRoot).TrimEnd('/');
        if (normalizedRoot.Length == 0)
        {
            return false;
        }

        if (normalizedPath.Equals(normalizedRoot, comparison))
        {
            return true;
        }

        return normalizedPath.StartsWith(normalizedRoot + "/", comparison);
    }

    /// <summary>
    /// Simple, allocation-light glob matcher supporting *, **, and ?.
    /// Retained as a general-purpose path glob utility; permissions use WildcardMatch.
    /// </summary>
    public static bool GlobMatch(
        string pattern,
        string text,
        bool ignoreCase = false,
        bool singleStarCrossesSlash = false)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return MatchCore(pattern.AsSpan(), text.AsSpan(), comparison, singleStarCrossesSlash);
    }

    private static bool MatchCore(
        ReadOnlySpan<char> pattern,
        ReadOnlySpan<char> text,
        StringComparison cmp,
        bool singleStarCrossesSlash)
    {
        var pi = 0;
        var ti = 0;

        while (pi < pattern.Length)
        {
            if (pattern[pi] == '*')
            {
                var isDoubleStar = pi + 1 < pattern.Length && pattern[pi + 1] == '*';
                if (isDoubleStar)
                {
                    pi += 2;
                    if (pi < pattern.Length && pattern[pi] == '/')
                    {
                        // Match zero or more directory segments (so **/foo matches foo and a/b/foo).
                        if (MatchCore(pattern[(pi + 1)..], text, cmp, singleStarCrossesSlash))
                        {
                            return true;
                        }

                        pi++;
                        for (var k = ti; k <= text.Length; k++)
                        {
                            if ((k == ti || text[k - 1] == '/') && MatchCore(pattern[pi..], text[k..], cmp, singleStarCrossesSlash))
                            {
                                return true;
                            }
                        }

                        return false;
                    }

                    if (pi == pattern.Length)
                    {
                        return true;
                    }

                    for (var k = ti; k <= text.Length; k++)
                    {
                        if (MatchCore(pattern[pi..], text[k..], cmp, singleStarCrossesSlash))
                        {
                            return true;
                        }
                    }

                    return false;
                }

                pi++;
                for (var k = ti; k <= text.Length; k++)
                {
                    if (!singleStarCrossesSlash && k > ti && text[k - 1] == '/')
                    {
                        break;
                    }

                    if (MatchCore(pattern[pi..], text[k..], cmp, singleStarCrossesSlash))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (ti >= text.Length)
            {
                return false;
            }

            if (pattern[pi] == '?')
            {
                if (!singleStarCrossesSlash && text[ti] == '/')
                {
                    return false;
                }

                pi++;
                ti++;
                continue;
            }

            if (!pattern.Slice(pi, 1).Equals(text.Slice(ti, 1), cmp))
            {
                return false;
            }

            pi++;
            ti++;
        }

        return ti == text.Length;
    }

    [GeneratedRegex(@"^local://(\d+)\.log$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SafeLocalLogRegex();
}
