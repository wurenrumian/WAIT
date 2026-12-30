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
/// Ordered permission evaluator.
/// Rules are merged highest-priority-first ([agent, managed, project(near->far), user, defaults])
/// and evaluated first-match-wins so project rules override user-level catch-all rules.
/// </summary>
public sealed partial class PermissionEngine
{
    private readonly IReadOnlyList<PermissionRule> _rules;

    public PermissionEngine(IReadOnlyList<PermissionRule> orderedRules)
    {
        _rules = orderedRules;
    }

    public static PermissionEngine FromLayers(params IReadOnlyList<PermissionRule>?[] layersHighToLow)
    {
        var merged = new List<PermissionRule>();
        foreach (var layer in layersHighToLow)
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

    public PermissionEffect Evaluate(string action, string resource)
    {
        // Built-in sandbox exemption for current session's overflow logs.
        if (action.Equals("read", StringComparison.OrdinalIgnoreCase) &&
            resource.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseSafeLocalLog(resource, out _)
                ? PermissionEffect.Allow
                : PermissionEffect.Deny;
        }

        var normalizedResource = NormalizeResource(action, resource);
        foreach (var rule in _rules)
        {
            if (!ActionMatches(rule.Action, action))
            {
                continue;
            }

            var normalizedPattern = NormalizeResource(action, rule.Resource);
            var isPathAction = IsPathAction(action);
            if (GlobMatch(
                normalizedPattern,
                normalizedResource,
                ignoreCase: OperatingSystem.IsWindows() && isPathAction,
                singleStarCrossesSlash: !isPathAction))
            {
                return rule.Effect;
            }
        }

        // Fail-safe default when no rule matches.
        return PermissionEffect.Ask;
    }

    private static bool ActionMatches(string ruleAction, string action)
    {
        return ruleAction == "*" || ruleAction.Equals(action, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPathAction(string action)
    {
        return action.Equals("read", StringComparison.OrdinalIgnoreCase) ||
               action.Equals("edit", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeResource(string action, string value)
    {
        return IsPathAction(action) ? value.Replace('\\', '/') : value;
    }

    /// <summary>
    /// Simple, allocation-light glob matcher supporting *, **, and ?.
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
