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
    private readonly PolicyEngine? _policies;

    public PermissionEngine(
        IReadOnlyList<PermissionRule> orderedRulesLowToHigh,
        string? home = null,
        PolicyEngine? policies = null)
    {
        ArgumentNullException.ThrowIfNull(orderedRulesLowToHigh);
        _home = string.IsNullOrEmpty(home)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : home;
        _policies = policies;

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

        var normalizedAction = NormalizeSlashes(action);
        var isShell = IsAction(normalizedAction, "shell");
        ShellCommandPolicy.Parsed? parsedShell = isShell ? ShellCommandPolicy.Parse(resource) : null;

        // Hard-deny policies run after permissions and saved approvals: they can turn an allow
        // or ask into deny, and can never grant access on their own.
        if (_policies is not null && _policies.IsDenied(action, resource, parsedShell))
        {
            return PermissionEffect.Deny;
        }

        // Virtual URI validation applies to every action; malformed URIs are rejected
        // outright so traversal cannot slip through non-read actions.
        if (resource.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseSafeLocalLog(resource, out _))
            {
                return PermissionEffect.Deny;
            }

            if (action.Equals("read", StringComparison.OrdinalIgnoreCase))
            {
                return PermissionEffect.Allow;
            }
        }
        else if (resource.StartsWith("skill://", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseSafeSkillUri(resource, out _))
            {
                return PermissionEffect.Deny;
            }

            if (action.Equals("read", StringComparison.OrdinalIgnoreCase))
            {
                return PermissionEffect.Allow;
            }
        }

        return isShell
            ? EvaluateShell(normalizedAction, resource, parsedShell!.Value)
            : EvaluateNonShell(normalizedAction, NormalizeSlashes(resource));
    }

    /// <summary>
    /// Evaluates a path-bearing action using the lexically normalized resource together with the
    /// link-resolved canonical path and (when inside <paramref name="cwd"/>) its workspace-relative
    /// form so neither <c>..</c> segments, absolute paths, nor in-workspace symlinks bypass relative
    /// deny/ask rules or hard-deny policies.
    /// </summary>
    internal PermissionEffect EvaluatePath(
        string action,
        string resource,
        string? cwd,
        string? canonicalPath = null)
    {
        action ??= string.Empty;
        resource ??= string.Empty;

        var normalizedAction = NormalizeSlashes(action);
        if (resource.StartsWith("local://", StringComparison.OrdinalIgnoreCase) ||
            resource.StartsWith("skill://", StringComparison.OrdinalIgnoreCase) ||
            resource.StartsWith("wait://", StringComparison.OrdinalIgnoreCase) ||
            IsAction(normalizedAction, "shell"))
        {
            return Evaluate(action, resource);
        }

        var normalizedRaw = NormalizeSlashes(resource);
        var lexical = NormalizePathResource(normalizedAction, normalizedRaw);
        var candidates = new List<string>(4) { lexical };

        void AddCandidate(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var norm = NormalizePathResource(normalizedAction, NormalizeSlashes(value));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var existing in candidates)
            {
                if (string.Equals(existing, norm, comparison))
                {
                    return;
                }
            }

            candidates.Add(norm);
        }

        if (!string.IsNullOrWhiteSpace(canonicalPath))
        {
            var resolvedCanonical = NormalizeSlashes(canonicalPath);
            if (!string.IsNullOrWhiteSpace(cwd))
            {
                var rel = TryMakeRelativeInside(canonicalPath, cwd);
                if (rel is not null)
                {
                    AddCandidate(rel);
                }
            }

            AddCandidate(resolvedCanonical);
        }

        if (_policies is not null)
        {
            foreach (var candidate in candidates)
            {
                if (_policies.IsDenied(action, candidate, parsedShell: null))
                {
                    return PermissionEffect.Deny;
                }
            }

            if (!string.Equals(normalizedRaw, lexical, StringComparison.Ordinal) &&
                _policies.IsDenied(action, normalizedRaw, parsedShell: null))
            {
                return PermissionEffect.Deny;
            }
        }

        var primary = EvaluateRulesWithMetadata(normalizedAction, candidates[0]);
        var combined = primary.Effect;
        for (var i = 1; i < candidates.Count; i++)
        {
            var secondary = EvaluateRulesWithMetadata(normalizedAction, candidates[i]);
            if (secondary.Effect != PermissionEffect.Allow &&
                (!secondary.IsCatchAll || primary.IsCatchAll || secondary.RuleIndex > primary.RuleIndex))
            {
                combined = Strictest(combined, secondary.Effect);
            }
        }

        if (!string.Equals(normalizedRaw, lexical, StringComparison.Ordinal))
        {
            var rawMatch = EvaluateRulesWithMetadata(normalizedAction, normalizedRaw);
            if (rawMatch.Effect != PermissionEffect.Allow &&
                (!rawMatch.IsCatchAll || primary.IsCatchAll || rawMatch.RuleIndex > primary.RuleIndex))
            {
                combined = Strictest(combined, rawMatch.Effect);
            }
        }

        return combined;
    }

    private PermissionEffect EvaluateNonShell(string normalizedAction, string normalizedResource)
    {
        var lexical = NormalizePathResource(normalizedAction, normalizedResource);
        var primary = EvaluateRulesWithMetadata(normalizedAction, lexical);
        if (string.Equals(normalizedResource, lexical, StringComparison.Ordinal))
        {
            return primary.Effect;
        }

        var rawMatch = EvaluateRulesWithMetadata(normalizedAction, normalizedResource);
        if (rawMatch.Effect != PermissionEffect.Allow &&
            (!rawMatch.IsCatchAll || primary.IsCatchAll || rawMatch.RuleIndex > primary.RuleIndex))
        {
            return Strictest(primary.Effect, rawMatch.Effect);
        }

        return primary.Effect;
    }

    private readonly record struct RuleMatch(PermissionEffect Effect, int RuleIndex, bool IsCatchAll);

    private RuleMatch EvaluateRulesWithMetadata(string normalizedAction, string resource)
    {
        var normalizedResource = NormalizeSlashes(resource);
        var ignoreCase = OperatingSystem.IsWindows();

        // last-match-wins: scan from the highest priority rule down.
        for (var i = _rules.Length - 1; i >= 0; i--)
        {
            var rule = _rules[i];
            if (!ActionMatches(rule.Action, normalizedAction))
            {
                continue;
            }

            if (ResourceMatches(normalizedAction, rule.Resource, normalizedResource, ignoreCase))
            {
                return new RuleMatch(rule.Effect, i, rule.Resource == "*");
            }
        }

        // Fail-safe default when no rule matches.
        return new RuleMatch(PermissionEffect.Ask, -1, true);
    }

    private PermissionEffect EvaluateRulesOnly(string normalizedAction, string resource) =>
        EvaluateRulesWithMetadata(normalizedAction, resource).Effect;

    /// <summary>
    /// Shell rules are evaluated per command: a compound command is split at unquoted control
    /// operators and command substitutions, every piece is evaluated, and the strictest effect
    /// wins (deny &gt; ask &gt; allow). An allow rule cannot approve a command by wildcard-matching
    /// across a control operator; deny/ask rules also see unquoted forms, leading NAME=value
    /// assignments, control keywords, wrappers, and executable basenames stripped.
    /// Input that cannot be tokenized never auto-allows.
    /// </summary>
    private PermissionEffect EvaluateShell(string normalizedAction, string command, ShellCommandPolicy.Parsed parsed)
    {
        var wholeMatch = EvaluateRulesWithMetadata(normalizedAction, command);
        var whole = wholeMatch.Effect;

        if (!parsed.HasControlSyntax)
        {
            var simple = ApplyStrippedRestrictions(normalizedAction, command, wholeMatch, whole);
            if (parsed.Uncertain)
            {
                simple = ApplyUncertainDenyFragments(normalizedAction, command, simple);
            }

            return parsed.Uncertain && simple == PermissionEffect.Allow
                ? PermissionEffect.Ask
                : simple;
        }

        // The whole-string verdict still contributes deny/ask rules that match the full command,
        // but an allow that matched across control operators is not trusted on its own.
        var combined = whole;

        if (parsed.Candidates.Count == 0)
        {
            combined = Strictest(combined, PermissionEffect.Ask);
        }

        foreach (var candidate in parsed.Candidates)
        {
            var candidateMatch = EvaluateRulesWithMetadata(normalizedAction, candidate);
            combined = Strictest(combined, candidateMatch.Effect);
            combined = ApplyStrippedRestrictions(normalizedAction, candidate, candidateMatch, combined);
        }

        if (parsed.Uncertain)
        {
            combined = ApplyUncertainDenyFragments(normalizedAction, command, combined);
            if (combined == PermissionEffect.Allow)
            {
                combined = PermissionEffect.Ask;
            }
        }

        return combined;
    }

    private PermissionEffect ApplyUncertainDenyFragments(string normalizedAction, string command, PermissionEffect current)
    {
        if (current == PermissionEffect.Deny)
        {
            return current;
        }

        foreach (var fragment in ShellCommandPolicy.ExtractUncertainDenyFragments(command))
        {
            var fragmentMatch = EvaluateRulesWithMetadata(normalizedAction, fragment);
            if (fragmentMatch.Effect == PermissionEffect.Deny)
            {
                return PermissionEffect.Deny;
            }

            foreach (var variant in ShellCommandPolicy.ExpandRestrictionVariants(fragment))
            {
                var match = EvaluateRulesWithMetadata(normalizedAction, variant.Command);
                if (match.Effect == PermissionEffect.Deny &&
                    (variant.IsControlPrefix || !match.IsCatchAll || fragmentMatch.IsCatchAll || match.RuleIndex > fragmentMatch.RuleIndex))
                {
                    return PermissionEffect.Deny;
                }
            }
        }

        return current;
    }

    private PermissionEffect ApplyStrippedRestrictions(
        string normalizedAction,
        string command,
        RuleMatch primaryMatch,
        PermissionEffect current)
    {
        foreach (var variant in ShellCommandPolicy.ExpandRestrictionVariants(command))
        {
            var match = EvaluateRulesWithMetadata(normalizedAction, variant.Command);
            if (match.Effect == PermissionEffect.Allow)
            {
                continue;
            }

            if (variant.IsControlPrefix || !match.IsCatchAll || primaryMatch.IsCatchAll || match.RuleIndex > primaryMatch.RuleIndex)
            {
                current = Strictest(current, match.Effect);
                if (current == PermissionEffect.Deny)
                {
                    return current;
                }
            }
        }

        return current;
    }

    private static PermissionEffect Strictest(PermissionEffect left, PermissionEffect right)
    {
        if (left == PermissionEffect.Deny || right == PermissionEffect.Deny)
        {
            return PermissionEffect.Deny;
        }

        return left == PermissionEffect.Ask || right == PermissionEffect.Ask
            ? PermissionEffect.Ask
            : PermissionEffect.Allow;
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
    public PermissionEffect CheckExternalDirectory(string path, string cwd, string? worktreeRoot = null) =>
        CheckExternalDirectory(path, cwd, worktreeRoot, out _);

    /// <summary>
    /// Same as <see cref="CheckExternalDirectory(string, string, string?)"/>, also returning the
    /// canonical link-resolved path so downstream permission/policy checks evaluate the true target
    /// rather than an unresolved symlink path.
    /// </summary>
    public PermissionEffect CheckExternalDirectory(
        string path,
        string cwd,
        string? worktreeRoot,
        out string canonicalPath)
    {
        canonicalPath = path ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return PermissionEffect.Ask;
        }

        if (path.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseSafeLocalLog(path, out _) ? PermissionEffect.Allow : PermissionEffect.Deny;
        }

        if (path.StartsWith("skill://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseSafeSkillUri(path, out _) ? PermissionEffect.Allow : PermissionEffect.Deny;
        }

        var ignoreCase = OperatingSystem.IsWindows();
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullPath = ResolveFullPath(path, cwd);
        if (fullPath is null)
        {
            // Fail closed when the path cannot be resolved.
            return PermissionEffect.Deny;
        }

        fullPath = ResolveLinks(fullPath);
        canonicalPath = fullPath;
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
            // The '*' branch must run before the literal comparison, otherwise a literal '*'
            // in the text is consumed as if it were the pattern character and the star is lost.
            if (pi < pattern.Length && pattern[pi] == '*')
            {
                starIndex = pi++;
                starMatch = ti;
            }
            else if (pi < pattern.Length && (pattern[pi] == '?' || CharsEqual(pattern[pi], text[ti], ignoreCase)))
            {
                pi++;
                ti++;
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

    private static bool ActionMatches(string ruleAction, string action)
    {
        // Rule actions are normalized once at construction; actions are normalized per Evaluate call.
        return WildcardMatch(ruleAction, action, ignoreCase: true);
    }

    private static bool ResourceMatches(string action, string pattern, string resource, bool ignoreCase)
    {
        // Patterns are normalized once at construction (ExpandHome) before reaching here.
        if (WildcardMatch(pattern, resource, ignoreCase))
        {
            return true;
        }

        // OpenCode shell trailing " *": "git status *" also matches the bare command "git status".
        var patternSpan = pattern.AsSpan();
        if (IsAction(action, "shell") &&
            patternSpan.Length > 2 &&
            patternSpan.EndsWith(" *", StringComparison.Ordinal))
        {
            return patternSpan[..^2].Equals(
                resource.AsSpan(),
                ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsHomeExpandableAction(string action)
    {
        // Any rule action pattern that can match a path-bearing action (including "*", glob, grep,
        // or wildcard variants) must expand ~ / $HOME, otherwise deny rules silently stop matching.
        foreach (var target in PathActions)
        {
            if (WildcardMatch(action, target, ignoreCase: true))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly string[] PathActions = ["read", "edit", "external_directory", "glob", "grep"];

    private static bool IsAction(string left, string right)
    {
        // Both sides are already slash-normalized by Evaluate/ResourceMatches.
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeSlashes(string value)
    {
        return value.Contains('\\') ? value.Replace('\\', '/') : value;
    }

    internal static string NormalizePathResource(string normalizedAction, string normalizedResource)
    {
        if (string.IsNullOrEmpty(normalizedResource))
        {
            return normalizedResource;
        }

        if (!IsAction(normalizedAction, "read") &&
            !IsAction(normalizedAction, "edit") &&
            !IsAction(normalizedAction, "external_directory"))
        {
            return normalizedResource;
        }

        if (normalizedResource.Contains("://", StringComparison.Ordinal))
        {
            return normalizedResource;
        }

        var prefix = string.Empty;
        var body = normalizedResource;
        var isRooted = false;

        if (body.StartsWith("~/", StringComparison.Ordinal))
        {
            prefix = "~/";
            body = body[2..];
        }
        else if (body.StartsWith("$HOME/", StringComparison.Ordinal))
        {
            prefix = "$HOME/";
            body = body[6..];
        }
        else if (body.StartsWith("//", StringComparison.Ordinal))
        {
            prefix = "//";
            body = body[2..];
            isRooted = true;
        }
        else if (body.Length >= 3 && char.IsLetter(body[0]) && body[1] == ':' && body[2] == '/')
        {
            prefix = body[..3];
            body = body[3..];
            isRooted = true;
        }
        else if (body.StartsWith('/'))
        {
            prefix = "/";
            body = body[1..];
            isRooted = true;
        }

        var segments = new List<string>();
        foreach (var rawPart in body.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawPart == ".")
            {
                continue;
            }

            if (rawPart == "..")
            {
                if (segments.Count > 0 && segments[^1] != "..")
                {
                    segments.RemoveAt(segments.Count - 1);
                }
                else if (!isRooted)
                {
                    segments.Add("..");
                }

                continue;
            }

            segments.Add(rawPart);
        }

        if (segments.Count == 0)
        {
            if (prefix.Length > 0)
            {
                return prefix;
            }

            return ".";
        }

        return prefix + string.Join('/', segments);
    }

    private static string? TryMakeRelativeInside(string canonicalPath, string cwd)
    {
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var resolvedCwd = ResolveLinks(Path.GetFullPath(cwd));
            var resolvedTarget = ResolveLinks(Path.GetFullPath(canonicalPath));
            if (!IsInside(resolvedTarget, resolvedCwd, comparison))
            {
                return null;
            }

            var rel = NormalizeSlashes(Path.GetRelativePath(resolvedCwd, resolvedTarget));
            return rel.StartsWith("..", StringComparison.Ordinal) ? null : rel;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsInsideRoot(string fullPath, string root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return IsInside(fullPath, root, comparison);
    }

    private static bool CharsEqual(char a, char b, bool ignoreCase)
    {
        if (a == b)
        {
            return true;
        }

        return ignoreCase && char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
    }

    private static string? ResolveFullPath(string path, string? baseDirectory)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                return Path.GetFullPath(path, baseDirectory);
            }

            return Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    internal static string ResolveLinks(string fullPath)
    {
        const int maxLinkHops = 32;
        try
        {
            var current = Path.GetFullPath(fullPath);
            for (var hop = 0; hop < maxLinkHops; hop++)
            {
                var root = Path.GetPathRoot(current);
                if (string.IsNullOrEmpty(root))
                {
                    return current;
                }

                var relative = current[root.Length..];
                var segments = relative.Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries);

                var prefix = root;
                var redirected = false;
                for (var i = 0; i < segments.Length; i++)
                {
                    prefix = Path.Combine(prefix, segments[i]);
                    if (!File.Exists(prefix) && !Directory.Exists(prefix))
                    {
                        // Append remaining non-existent segments as-is.
                        for (var j = i + 1; j < segments.Length; j++)
                        {
                            prefix = Path.Combine(prefix, segments[j]);
                        }

                        return Path.GetFullPath(prefix);
                    }

                    var target = File.ResolveLinkTarget(prefix, returnFinalTarget: true);
                    if (target is not null &&
                        !string.Equals(target.FullName, prefix, OperatingSystem.IsWindows()
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal))
                    {
                        var rebuilt = target.FullName;
                        for (var j = i + 1; j < segments.Length; j++)
                        {
                            rebuilt = Path.Combine(rebuilt, segments[j]);
                        }

                        current = Path.GetFullPath(rebuilt);
                        redirected = true;
                        break;
                    }
                }

                if (!redirected)
                {
                    return Path.GetFullPath(prefix);
                }
            }

            return current;
        }
        catch
        {
            return fullPath;
        }
    }

    private static bool IsInside(string fullPath, string? root, StringComparison comparison)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        var resolvedRoot = ResolveFullPath(root!, null);
        if (resolvedRoot is null)
        {
            return false;
        }

        resolvedRoot = ResolveLinks(resolvedRoot);

        var normalizedPath = NormalizeSlashes(fullPath).TrimEnd('/').AsSpan();
        var normalizedRoot = NormalizeSlashes(resolvedRoot).TrimEnd('/').AsSpan();
        if (normalizedRoot.Length == 0)
        {
            // Unix root "/": every absolute path is inside it.
            return normalizedPath.StartsWith('/');
        }

        if (normalizedPath.Equals(normalizedRoot, comparison))
        {
            return true;
        }

        return normalizedPath.Length > normalizedRoot.Length &&
               normalizedPath[normalizedRoot.Length] == '/' &&
               normalizedPath.StartsWith(normalizedRoot, comparison);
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
        pattern ??= string.Empty;
        text ??= string.Empty;

        var m = pattern.Length;
        var n = text.Length;
        if (m == 0)
        {
            return n == 0;
        }

        // Iterative DP over pattern rows keeps pathological patterns (*a*a*a*...b, **/**/**)
        // linear in O(m*n) time with no recursion/backtracking blow-up.
        // Only rows pi+1..pi+3 are ever referenced, so 4 rolling rows suffice.
        var rows = new bool[4][];
        for (var i = 0; i < 4; i++)
        {
            rows[i] = new bool[n + 1];
        }

        bool[] Row(int index) => rows[index & 3];

        // Base row: empty pattern matches only empty text.
        var baseRow = Row(m);
        Array.Clear(baseRow);
        baseRow[n] = true;

        for (var pi = m - 1; pi >= 0; pi--)
        {
            var row = Row(pi);
            Array.Clear(row);
            var p = pattern[pi];

            if (p == '*')
            {
                if (pi + 1 < m && pattern[pi + 1] == '*')
                {
                    var dpi = pi + 2;
                    if (dpi < m && pattern[dpi] == '/')
                    {
                        // "**/": zero segments (skip "**/") or match after any '/' boundary.
                        var after = Row(dpi + 1);
                        var anyAfterSlash = false;
                        for (var ti = n; ti >= 0; ti--)
                        {
                            if (ti < n && text[ti] == '/' && after[ti + 1])
                            {
                                anyAfterSlash = true;
                            }

                            row[ti] = after[ti] || anyAfterSlash;
                        }
                    }
                    else if (dpi >= m)
                    {
                        // Trailing "**" matches everything including empty.
                        for (var ti = 0; ti <= n; ti++)
                        {
                            row[ti] = true;
                        }
                    }
                    else
                    {
                        var next = Row(dpi);
                        row[n] = next[n];
                        for (var ti = n - 1; ti >= 0; ti--)
                        {
                            row[ti] = next[ti] || row[ti + 1];
                        }
                    }
                }
                else
                {
                    var next = Row(pi + 1);
                    if (singleStarCrossesSlash)
                    {
                        row[n] = next[n];
                        for (var ti = n - 1; ti >= 0; ti--)
                        {
                            row[ti] = next[ti] || row[ti + 1];
                        }
                    }
                    else
                    {
                        row[n] = next[n];
                        for (var ti = n - 1; ti >= 0; ti--)
                        {
                            row[ti] = next[ti] || (text[ti] != '/' && row[ti + 1]);
                        }
                    }
                }
            }
            else
            {
                var next = Row(pi + 1);
                if (p == '?')
                {
                    for (var ti = 0; ti < n; ti++)
                    {
                        row[ti] = next[ti + 1] && (singleStarCrossesSlash || text[ti] != '/');
                    }

                    row[n] = false;
                }
                else
                {
                    for (var ti = 0; ti < n; ti++)
                    {
                        row[ti] = next[ti + 1] && CharsEqual(p, text[ti], ignoreCase);
                    }

                    row[n] = false;
                }
            }
        }

        return Row(0)[0];
    }

    [GeneratedRegex(@"^local://(\d+)\.log$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SafeLocalLogRegex();
}
