namespace Wait.Cli.Config;

public enum PolicyEffect
{
    Allow,
    Deny,
}

public sealed record PolicyRule(
    string Action,
    string Resource,
    PolicyEffect Effect);

/// <summary>
/// OpenCode v2 policy evaluator subset: binary <c>tool.use</c> statements evaluated low -> high
/// priority with last-match-wins. Policies only ever tighten: matching <c>deny</c> turns an
/// allow/ask permission decision into deny; matching <c>allow</c> only lifts an earlier policy
/// deny and never grants access by itself.
/// </summary>
public sealed class PolicyEngine
{
    public static readonly PolicyEngine Empty = new([]);

    private readonly PolicyRule[] _rules;
    private readonly string? _home;

    public PolicyEngine(IReadOnlyList<PolicyRule> orderedRulesLowToHigh, string? home = null)
    {
        ArgumentNullException.ThrowIfNull(orderedRulesLowToHigh);
        _home = string.IsNullOrEmpty(home)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : home;
        _rules = new PolicyRule[orderedRulesLowToHigh.Count];
        for (var i = 0; i < orderedRulesLowToHigh.Count; i++)
        {
            var rule = orderedRulesLowToHigh[i];
            _rules[i] = new PolicyRule(
                NormalizeSlashes(rule.Action ?? string.Empty),
                NormalizePolicyResource(rule.Resource ?? string.Empty, _home),
                rule.Effect);
        }
    }

    /// <summary>Number of effective policy rules (ordered low -> high priority).</summary>
    public int Count => _rules.Length;

    /// <summary>
    /// Returns true when a <c>tool.use</c> policy denies the given permission action/resource check.
    /// Shell commands are additionally checked per compound-command segment and after stripping
    /// leading <c>NAME=value</c> assignments so hard denies cannot be sidestepped.
    /// </summary>
    public bool IsDenied(string action, string resource) =>
        IsDenied(action, resource, parsedShell: null);

    internal bool IsDenied(string action, string resource, ShellCommandPolicy.Parsed? parsedShell)
    {
        if (_rules.Length == 0)
        {
            return false;
        }

        var normalizedAction = NormalizeSlashes(action ?? string.Empty);
        var rawResource = resource ?? string.Empty;

        if (!IsShell(normalizedAction))
        {
            var normalizedResource = NormalizeSlashes(rawResource);
            var lexical = PermissionEngine.NormalizePathResource(normalizedAction, normalizedResource);
            var (primaryEffect, primaryIndex, primaryCatchAll) = EvaluateResourceWithMetadata(normalizedAction, lexical);
            if (primaryEffect == PolicyEffect.Deny)
            {
                return true;
            }

            if (!string.Equals(normalizedResource, lexical, StringComparison.Ordinal))
            {
                var (rawEffect, rawIndex, rawCatchAll) = EvaluateResourceWithMetadata(normalizedAction, normalizedResource);
                if (rawEffect == PolicyEffect.Deny && (!rawCatchAll || primaryCatchAll || rawIndex > primaryIndex))
                {
                    return true;
                }
            }

            return false;
        }

        if (IsShellSegmentDenied(normalizedAction, rawResource))
        {
            return true;
        }

        var parsed = parsedShell ?? ShellCommandPolicy.Parse(rawResource);
        foreach (var candidate in parsed.Candidates)
        {
            if (IsShellSegmentDenied(normalizedAction, candidate))
            {
                return true;
            }
        }

        if (parsed.Uncertain)
        {
            foreach (var fragment in ShellCommandPolicy.ExtractUncertainDenyFragments(rawResource))
            {
                if (IsShellSegmentDenied(normalizedAction, fragment))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool IsShellSegmentDenied(string normalizedAction, string segment)
    {
        var (primaryEffect, primaryIndex, primaryCatchAll) = EvaluateResourceWithMetadata(normalizedAction, segment);
        if (primaryEffect == PolicyEffect.Deny)
        {
            return true;
        }

        foreach (var variant in ShellCommandPolicy.ExpandRestrictionVariants(segment))
        {
            var (effect, index, catchAll) = EvaluateResourceWithMetadata(normalizedAction, variant.Command);
            if (effect == PolicyEffect.Deny &&
                (variant.IsControlPrefix || !catchAll || primaryCatchAll || index > primaryIndex))
            {
                return true;
            }
        }

        return false;
    }

    private (PolicyEffect Effect, int RuleIndex, bool IsCatchAll) EvaluateResourceWithMetadata(string action, string resource)
    {
        var candidate = NormalizeSlashes(action) + ":" + NormalizeSlashes(resource);
        var isShell = IsShell(action);
        var ignoreCase = OperatingSystem.IsWindows();
        for (var i = _rules.Length - 1; i >= 0; i--)
        {
            var rule = _rules[i];
            if (!string.Equals(rule.Action, "tool.use", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ResourceMatches(rule.Resource, candidate, isShell, ignoreCase))
            {
                var isCatchAll = rule.Resource == "*" || rule.Resource.EndsWith(":*", StringComparison.Ordinal);
                return (rule.Effect, i, isCatchAll);
            }
        }

        return (PolicyEffect.Allow, -1, true);
    }

    private static bool ResourceMatches(string pattern, string candidate, bool isShell, bool ignoreCase)
    {
        if (PermissionEngine.WildcardMatch(pattern, candidate, ignoreCase))
        {
            return true;
        }

        if (!isShell)
        {
            return false;
        }

        // OpenCode policy short form: "shell:git push *" also matches "shell:git push".
        var span = pattern.AsSpan();
        return span.Length > 2 &&
               span.EndsWith(" *", StringComparison.Ordinal) &&
               span[..^2].Equals(
                   candidate.AsSpan(),
                   ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static string NormalizePolicyResource(string resource, string? home)
    {
        var normalized = NormalizeSlashes(resource);
        if (normalized.Length == 0 || normalized == "*" || normalized.EndsWith(":*", StringComparison.Ordinal))
        {
            return normalized;
        }

        var colon = normalized.IndexOf(':');
        if (colon <= 0)
        {
            return normalized;
        }

        var action = normalized[..colon];
        var value = PermissionEngine.ExpandHome(action, normalized[(colon + 1)..], home);
        return action + ":" + value;
    }

    private static bool IsShell(string action) =>
        string.Equals(action, "shell", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeSlashes(string value) =>
        value.Contains('\\') ? value.Replace('\\', '/') : value;
}
