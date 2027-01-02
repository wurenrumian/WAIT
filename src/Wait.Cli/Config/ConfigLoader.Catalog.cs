using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Wait.Cli.Config;

public static partial class ConfigLoader
{
    private static Dictionary<string, object?> BuildCompatTree(OmpCompatSnapshot compat)
    {
        var providers = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in compat.Providers)
        {
            var node = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["api"] = p.DefaultApi,
            };
            if (p.BaseUrl is not null) node["baseUrl"] = p.BaseUrl;
            if (p.Auth is not null) node["auth"] = p.Auth;
            if (p.PromptCacheSessionHeader is not null) node["promptCacheSessionHeader"] = p.PromptCacheSessionHeader;
            providers[p.Name] = node;
        }

        var models = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var m in compat.Models)
        {
            var node = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["provider"] = m.Provider,
                ["api"] = m.Api,
                ["name"] = m.Name,
                ["contextWindow"] = m.ContextWindow,
                ["maxOutput"] = m.MaxTokens,
            };
            if (m.Vision)
            {
                // Compat only knows positively-detected vision; omitting false preserves
                // "undeclared" so WAIT does not hard-disable images for unknown models.
                node["vision"] = true;
            }

            node["reasoning"] = m.Reasoning;
            if (m.ThinkingEfforts.Count > 0 || m.Reasoning)
            {
                var thinking = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["mode"] = "effort",
                };
                if (m.ThinkingEfforts.Count > 0)
                {
                    thinking["efforts"] = m.ThinkingEfforts.Select(e => (object?)e).ToList();
                }

                node["thinking"] = thinking;
            }

            models[m.FullId] = node;
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["providers"] = providers,
            ["models"] = models,
        };
    }


    private static bool TryGetKey(Dictionary<string, object?> dict, string name, out string actualKey)
    {
        if (dict.ContainsKey(name))
        {
            actualKey = name;
            return true;
        }

        foreach (var key in dict.Keys)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                actualKey = key;
                return true;
            }
        }

        actualKey = name;
        return false;
    }

    private static void SetKey(Dictionary<string, object?> dict, string name, object? value)
    {
        if (TryGetKey(dict, name, out var actualKey))
        {
            dict[actualKey] = value;
            return;
        }

        dict[name] = value;
    }

    private static bool RemoveKey(Dictionary<string, object?> dict, string name)
    {
        if (TryGetKey(dict, name, out var actualKey))
        {
            return dict.Remove(actualKey);
        }

        return false;
    }

    private static bool TryGetLong(object? value, out long number)
    {
        switch (value)
        {
            case long l:
                number = l;
                return true;
            case int i:
                number = i;
                return true;
            case double d when double.IsFinite(d) &&
                               d >= long.MinValue &&
                               d < 9223372036854775808.0 &&
                               Math.Abs(d % 1) < double.Epsilon:
                number = (long)d;
                return true;
            default:
                number = 0;
                return false;
        }
    }

    private static string? GetStringValue(Dictionary<string, object?> dict, string name)
    {
        return TryGetKey(dict, name, out var key) && dict[key] is string value ? value : null;
    }

    private static bool TryGetLongValue(Dictionary<string, object?> dict, string name, out long number)
    {
        number = 0;
        return TryGetKey(dict, name, out var key) && TryGetLong(dict[key], out number);
    }

    // ------------------------------------------------------------------ permissions assembly

    private static List<PermissionRuleConfig> BuildOrderedPermissions(
        List<AppliedLayer> applied,
        AgentConfig? activeAgent,
        ConfigLoadOptions options,
        List<string> warnings)
    {
        var home = ResolveHome(options);
        var rules = new List<PermissionRuleConfig>();
        foreach (var baseRule in PermissionEngine.BasePolicy)
        {
            rules.Add(PermissionRuleConfig.FromRule(baseRule));
        }

        foreach (var layer in applied)
        {
            if (layer.Layer == "user")
            {
                AddLayerPermissionRules(rules, layer, options, warnings, home);
            }
        }

        // Reverse apply order: direct files far -> near, then .wait far -> near (.wait wins).
        for (var i = applied.Count - 1; i >= 0; i--)
        {
            if (applied[i].Layer == "project")
            {
                AddLayerPermissionRules(rules, applied[i], options, warnings, home);
            }
        }

        foreach (var layer in applied)
        {
            if (layer.Layer == "overlay")
            {
                AddLayerPermissionRules(rules, layer, options, warnings, home);
            }
        }

        if (activeAgent?.Permissions is { Count: > 0 } agentRules)
        {
            foreach (var rule in agentRules)
            {
                // Copy: never mutate the agent's parsed rule objects in place.
                rules.Add(new PermissionRuleConfig
                {
                    Action = rule.Action,
                    Resource = PermissionEngine.ExpandHome(rule.Action, rule.Resource, home),
                    Effect = rule.Effect,
                });
            }
        }

        foreach (var layer in applied)
        {
            if (layer.Layer == "managed")
            {
                AddLayerPermissionRules(rules, layer, options, warnings, home);
            }
        }

        return rules;
    }

    private static void AddLayerPermissionRules(
        List<PermissionRuleConfig> output,
        AppliedLayer layer,
        ConfigLoadOptions options,
        List<string> warnings,
        string? home)
    {
        if (!TryGetKey(layer.Tree, "permissions", out var key) || layer.Tree[key] is null)
        {
            return;
        }

        if (layer.Tree[key] is not List<object?> raw)
        {
            AddWarning(warnings, $"invalid permissions in {layer.Path}: expected an array of rules");
            return;
        }

        var list = InterpolateValue(raw, options, warnings) as List<object?> ?? raw;
        for (var i = 0; i < list.Count; i++)
        {
            var item = list[i];
            if (item is not Dictionary<string, object?> ruleMap)
            {
                AddWarning(warnings, $"invalid permission rule in {layer.Path}: expected an object");
                continue;
            }

            var action = GetStringValue(ruleMap, "action") ?? string.Empty;
            var resource = GetStringValue(ruleMap, "resource") ?? string.Empty;
            var effect = GetStringValue(ruleMap, "effect") ?? "ask";
            ValidatePermissionRule(action, resource, effect, $"{layer.Path} (permissions[{i}])", warnings);

            output.Add(new PermissionRuleConfig
            {
                Action = action,
                Resource = PermissionEngine.ExpandHome(action, resource, home),
                Effect = effect,
            });
        }
    }

    // ------------------------------------------------------------------ policies assembly

    /// <summary>
    /// Policies evaluate with reversed layer precedence: broader/higher authority wins, so project
    /// policies come first (lowest), then user, explicit overlay, and managed (highest). Within
    /// the project layer the applied-file order already puts near .wait files first and outer
    /// direct files last, so outer direct policies override inner/direct/.wait ones.
    /// </summary>
    private static List<PolicyRuleConfig> BuildOrderedPolicies(
        List<AppliedLayer> applied,
        ConfigLoadOptions options,
        List<string> warnings)
    {
        var home = ResolveHome(options);
        var rules = new List<PolicyRuleConfig>();
        foreach (var layer in applied)
        {
            if (layer.Layer == "project")
            {
                AddLayerPolicyRules(rules, layer, options, warnings, home);
            }
        }

        foreach (var layer in applied)
        {
            if (layer.Layer == "user")
            {
                AddLayerPolicyRules(rules, layer, options, warnings, home);
            }
        }

        foreach (var layer in applied)
        {
            if (layer.Layer == "overlay")
            {
                AddLayerPolicyRules(rules, layer, options, warnings, home);
            }
        }

        foreach (var layer in applied)
        {
            if (layer.Layer == "managed")
            {
                AddLayerPolicyRules(rules, layer, options, warnings, home);
            }
        }

        return rules;
    }

    private static void AddLayerPolicyRules(
        List<PolicyRuleConfig> output,
        AppliedLayer layer,
        ConfigLoadOptions options,
        List<string> warnings,
        string? home)
    {
        if (!TryGetKey(layer.Tree, "policies", out var key) || layer.Tree[key] is null)
        {
            return;
        }

        if (layer.Tree[key] is not List<object?> raw)
        {
            AddWarning(warnings, $"invalid policies in {layer.Path}: expected an array of rules");
            return;
        }

        var list = InterpolateValue(raw, options, warnings) as List<object?> ?? raw;
        for (var i = 0; i < list.Count; i++)
        {
            var item = list[i];
            if (item is not Dictionary<string, object?> ruleMap)
            {
                AddWarning(warnings, $"invalid policy rule in {layer.Path}: expected an object");
                continue;
            }

            var action = GetStringValue(ruleMap, "action") ?? string.Empty;
            var resource = GetStringValue(ruleMap, "resource") ?? string.Empty;
            var effect = GetStringValue(ruleMap, "effect") ?? string.Empty;
            if (!ValidatePolicyRule(action, resource, effect, $"{layer.Path} (policies[{i}])", warnings))
            {
                continue;
            }

            output.Add(new PolicyRuleConfig
            {
                Action = action.Trim().ToLowerInvariant(),
                Resource = ExpandPolicyResource(action.Trim(), resource, home),
                Effect = effect.Trim().ToLowerInvariant(),
            });
        }
    }

    private static bool ValidatePolicyRule(
        string action,
        string resource,
        string effect,
        string where,
        List<string> warnings)
    {
        var valid = true;
        if (!string.Equals(action.Trim(), "tool.use", StringComparison.OrdinalIgnoreCase))
        {
            AddWarning(
                warnings,
                string.IsNullOrWhiteSpace(action)
                    ? $"invalid policy rule missing action in {where}"
                    : $"unsupported policy action '{action.Trim()}' in {where} (only tool.use is supported; rule ignored)");
            valid = false;
        }

        if (string.IsNullOrWhiteSpace(resource))
        {
            AddWarning(warnings, $"invalid policy rule missing resource in {where}");
            valid = false;
        }

        var normalizedEffect = effect.Trim().ToLowerInvariant();
        if (normalizedEffect is not ("allow" or "deny"))
        {
            AddWarning(warnings, $"invalid policy effect '{effect}' in {where} (expected allow or deny)");
            valid = false;
        }

        return valid;
    }

    private static string ExpandPolicyResource(string action, string resource, string? home)
    {
        if (!string.Equals(action, "tool.use", StringComparison.OrdinalIgnoreCase))
        {
            return resource;
        }

        var normalized = resource.Contains('\\') ? resource.Replace('\\', '/') : resource;
        if (normalized.Length == 0 || normalized == "*" || normalized.EndsWith(":*", StringComparison.Ordinal))
        {
            return normalized;
        }

        var colon = normalized.IndexOf(':');
        if (colon <= 0)
        {
            return normalized;
        }

        var permissionAction = normalized[..colon];
        return permissionAction + ":" + PermissionEngine.ExpandHome(permissionAction, normalized[(colon + 1)..], home);
    }

    // ------------------------------------------------------------------ env

    private static string? GetEnv(ConfigLoadOptions options, string name)
    {
        if (options.Env is null)
        {
            return Environment.GetEnvironmentVariable(name);
        }

        if (options.Env.TryGetValue(name, out var exact))
        {
            return exact;
        }

        foreach (var (key, value) in options.Env)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    private static void ExpandInstructionHomes(Dictionary<string, object?> tree, ConfigLoadOptions options)
    {
        if (!TryGetKey(tree, "instructions", out var key) || tree[key] is not List<object?> list)
        {
            return;
        }

        var home = ResolveHome(options);
        if (string.IsNullOrWhiteSpace(home))
        {
            return;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is string pattern && TryExpandHomePath(pattern, home!, out var expanded))
            {
                list[i] = expanded;
            }
        }
    }

    private static bool TryExpandHomePath(string path, string home, out string expanded)
    {
        expanded = path;
        if (path == "~")
        {
            expanded = home;
            return true;
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            expanded = home.TrimEnd('/', '\\') + "/" + path[2..].Replace('\\', '/');
            return true;
        }

        return false;
    }

    private static WaitConfig DeserializeConfig(Dictionary<string, object?> merged, List<string> warnings)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                WriteValue(writer, merged);
            }

            var parsed = JsonSerializer.Deserialize(buffer.WrittenSpan, WaitJsonContext.Compact.WaitConfig);
            return parsed ?? new WaitConfig();
        }
        catch (JsonException ex)
        {
            warnings.Add($"invalid config: {ex.Message}");
            return DeserializeSections(merged, warnings);
        }
    }

    private static WaitConfig DeserializeSections(Dictionary<string, object?> merged, List<string> warnings)
    {
        var result = new WaitConfig();
        foreach (var (key, value) in merged)
        {
            try
            {
                var buffer = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName(key);
                    WriteValue(writer, value);
                    writer.WriteEndObject();
                }

                var section = JsonSerializer.Deserialize(buffer.WrittenSpan, WaitJsonContext.Compact.WaitConfig);
                if (section is not null)
                {
                    MergeSection(result, section);
                }
            }
            catch (JsonException ex)
            {
                AddWarning(warnings, $"invalid config section '{key}': {ex.Message}");
            }
        }

        return result;
    }

    private static void MergeSection(WaitConfig target, WaitConfig section)
    {
        target.Schema ??= section.Schema;
        target.Model ??= section.Model;
        target.DefaultAgent ??= section.DefaultAgent;
        target.Agents ??= section.Agents;
        target.Permissions ??= section.Permissions;
        target.Mcp ??= section.Mcp;
        target.Compaction ??= section.Compaction;
        target.Instructions ??= section.Instructions;
        target.Skills ??= section.Skills;
        target.SkillsOptions ??= section.SkillsOptions;
        target.Commands ??= section.Commands;
        target.Command ??= section.Command;
        target.Shell ??= section.Shell;
        target.ToolOutput ??= section.ToolOutput;
        target.Images ??= section.Images;
        target.CodeMode ??= section.CodeMode;
        target.Providers ??= section.Providers;
        target.Models ??= section.Models;
        target.Websearch ??= section.Websearch;
        target.Sessions ??= section.Sessions;
        target.Context ??= section.Context;
        target.Runtime ??= section.Runtime;
        target.Retry ??= section.Retry;
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case Dictionary<string, object?> dict:
                writer.WriteStartObject();
                foreach (var (key, child) in dict)
                {
                    writer.WritePropertyName(key);
                    WriteValue(writer, child);
                }

                writer.WriteEndObject();
                break;
            case List<object?> list:
                writer.WriteStartArray();
                foreach (var item in list)
                {
                    WriteValue(writer, item);
                }

                writer.WriteEndArray();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }

    internal static AgentConfig? FindActiveAgent(WaitConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.DefaultAgent))
        {
            return FindAgent(cfg.Agents, cfg.DefaultAgent);
        }

        return FindAgent(cfg.Agents, "build");
    }

    private static AgentConfig? FindAgent(Dictionary<string, AgentConfig>? agents, string? name)
    {
        if (agents is null || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        AgentConfig? match = null;
        if (agents.TryGetValue(name, out var exact))
        {
            match = exact;
        }
        else
        {
            foreach (var (key, value) in agents)
            {
                if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    match = value;
                    break;
                }
            }
        }

        return match is { IsAvailable: true } ? match : null;
    }

    // ------------------------------------------------------------------ catalog

    private sealed class ProviderAcc
    {
        public string Name = "";
        public string? Api;
        public string? BaseUrl;
        public string? Auth;
        public string? ApiKeyEnv;
        public string? ApiKey;
        public string? PromptCacheSessionHeader;
        public Dictionary<string, string>? Headers;
        public string? Npm;
        public string? DisplayName;
        public long? TimeoutMs;
    }

    private static ModelCatalog BuildCatalog(
        WaitConfig cfg,
        AgentConfig? activeAgent,
        OmpCompatSnapshot compat,
        List<string> warnings)
    {
        var providerAccs = new Dictionary<string, ProviderAcc>(StringComparer.OrdinalIgnoreCase);
        var providerOrder = new List<string>();

        ProviderAcc GetProviderAcc(string name)
        {
            if (!providerAccs.TryGetValue(name, out var acc))
            {
                acc = new ProviderAcc { Name = name };
                providerAccs[name] = acc;
                providerOrder.Add(name);
            }

            return acc;
        }

        foreach (var (name, pc) in cfg.Providers!)
        {
            var acc = GetProviderAcc(name);
            // ConfigLoader.NormalizeProvider already flattened provider.options into the flat fields.
            if (pc.Api is not null) acc.Api = pc.Api;
            if (pc.BaseUrl is not null) acc.BaseUrl = pc.BaseUrl;
            if (pc.Auth is not null) acc.Auth = pc.Auth;
            if (pc.ApiKeyEnv is not null) acc.ApiKeyEnv = pc.ApiKeyEnv;
            if (pc.ApiKey is not null) acc.ApiKey = pc.ApiKey;
            if (pc.PromptCacheSessionHeader is not null) acc.PromptCacheSessionHeader = pc.PromptCacheSessionHeader;
            if (pc.Npm is not null) acc.Npm = pc.Npm;
            if (pc.Name is not null) acc.DisplayName = pc.Name;
            if (pc.TimeoutMs is not null) acc.TimeoutMs = pc.TimeoutMs;
            if (pc.Headers is not null)
            {
                acc.Headers = new Dictionary<string, string>(pc.Headers, StringComparer.Ordinal);
            }
        }

        var providers = new Dictionary<string, ResolvedProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in providerOrder)
        {
            var acc = providerAccs[name];
            providers[name] = new ResolvedProvider(
                Name: name,
                Api: string.IsNullOrWhiteSpace(acc.Api) ? "openai-completions" : acc.Api!,
                BaseUrl: TrimTrailingSlash(acc.BaseUrl),
                Auth: acc.Auth,
                ApiKeyEnv: acc.ApiKeyEnv,
                ApiKey: acc.ApiKey,
                PromptCacheSessionHeader: acc.PromptCacheSessionHeader,
                Headers: acc.Headers,
                Npm: acc.Npm,
                DisplayName: acc.DisplayName,
                TimeoutMs: acc.TimeoutMs,
                RetryAttempts: cfg.Retry?.Attempts,
                RetryMaxDelayMs: cfg.Retry?.MaxDelayMs);
        }

        var models = new List<ResolvedModel>();
        foreach (var (id, mc) in cfg.Models!)
        {
            var providerName = mc.Provider;
            if (string.IsNullOrWhiteSpace(providerName))
            {
                var slash = id.IndexOf('/');
                if (slash > 0)
                {
                    var prefix = id[..slash];
                    if (providerAccs.ContainsKey(prefix))
                    {
                        providerName = prefix;
                    }
                }

                providerName ??= "";
            }

            var providerApi = providers.TryGetValue(providerName, out var resolvedProvider) && !string.IsNullOrWhiteSpace(resolvedProvider.Api)
                ? resolvedProvider.Api
                : "openai-completions";

            var reasoning = mc.Reasoning ?? DeriveReasoning(mc);
            var efforts = mc.Thinking?.Efforts is { Count: > 0 } list
                ? (IReadOnlyList<string>)list.ToArray()
                : [];
            var contextWindow = mc.ContextWindow ?? mc.Limit?.Context;
            var maxOutput = mc.MaxOutput ?? mc.Limit?.Output ?? mc.MaxTokens;
            var variants = mc.Variants is { Count: > 0 }
                ? new Dictionary<string, ModelVariantConfig>(mc.Variants, StringComparer.OrdinalIgnoreCase)
                : null;

            models.Add(new ResolvedModel(
                Id: id,
                Provider: providerName,
                Api: !string.IsNullOrWhiteSpace(mc.Api) ? mc.Api! : providerApi,
                Name: string.IsNullOrWhiteSpace(mc.Name) ? id : mc.Name!,
                ContextWindow: contextWindow is > 0 ? contextWindow.Value : 200000,
                MaxOutput: maxOutput is > 0 ? maxOutput.Value : 8192,
                Vision: mc.Vision,
                Reasoning: reasoning,
                ThinkingEfforts: efforts,
                ToolCall: mc.ToolCall ?? true,
                Variants: variants,
                Compatibility: mc.Compatibility,
                Options: mc.Options));
        }

        string? defaultModelId = null;
        var candidate = FirstNonEmpty(cfg.Model, activeAgent?.Model, compat.DefaultModelId);
        if (candidate is not null)
        {
            var matched = models.FirstOrDefault(m => m.Id.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                ?? models.FirstOrDefault(m => m.Id.EndsWith("/" + candidate, StringComparison.OrdinalIgnoreCase));
            defaultModelId = matched?.Id;
            if (matched is null)
            {
                var available = models.Count == 0
                    ? "no models configured"
                    : "configured: " + string.Join(", ", models.Take(5).Select(m => m.Id)) +
                      (models.Count > 5 ? ", …" : string.Empty);
                AddWarning(warnings, $"model '{candidate}' does not match any configured model ({available})");
            }
        }

        return new ModelCatalog
        {
            Models = models,
            Providers = providers,
            DefaultModelId = defaultModelId,
        };
    }

    private static bool DeriveReasoning(ModelConfig mc)
    {
        var thinking = mc.Thinking;
        if (thinking is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(thinking.Mode))
        {
            return !thinking.Mode.Equals("none", StringComparison.OrdinalIgnoreCase) &&
                   !thinking.Mode.Equals("off", StringComparison.OrdinalIgnoreCase);
        }

        return thinking.Efforts is { Count: > 0 };
    }

    private static string? TrimTrailingSlash(string? value)
    {
        if (value is null)
        {
            return null;
        }

        return value.Length > 1 ? value.TrimEnd('/') : value;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }
}
