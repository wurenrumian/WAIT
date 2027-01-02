using System.Globalization;

namespace Wait.Cli.Config;

public static partial class ConfigLoader
{
    private static void NormalizeProviders(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        // OpenCode uses the singular top-level `provider`; wait used `providers`. Both are accepted.
        if (TryGetKey(tree, "provider", out var providerKey))
        {
            if (tree[providerKey] is Dictionary<string, object?> singular)
            {
                RemoveKey(tree, "provider");
                if (TryGetKey(tree, "providers", out var existingKey) &&
                    tree[existingKey] is Dictionary<string, object?> existing)
                {
                    foreach (var (name, value) in singular)
                    {
                        existing[name] = value;
                    }

                    SetKey(tree, "providers", existing);
                }
                else
                {
                    SetKey(tree, "providers", singular);
                }
            }
            else if (tree[providerKey] is not null)
            {
                AddWarning(warnings, $"invalid provider in {path}: expected an object map");
                RemoveKey(tree, "provider");
            }
        }

        if (TryGetKey(tree, "providers", out var providersKey))
        {
            if (tree[providersKey] is Dictionary<string, object?> providers)
            {
                foreach (var (name, value) in providers)
                {
                    if (value is Dictionary<string, object?> provider)
                    {
                        NormalizeProvider(tree, name, provider, path, warnings);
                    }
                    else if (value is not null)
                    {
                        AddWarning(warnings, $"invalid providers.{name} in {path}: expected an object");
                    }
                }
            }
            else if (tree[providersKey] is not null)
            {
                AddWarning(warnings, $"invalid providers in {path}: expected an object map");
                RemoveKey(tree, "providers");
            }
        }

        NormalizeModelsMap(tree, path, warnings);
    }

    private static void NormalizeProvider(
        Dictionary<string, object?> tree,
        string name,
        Dictionary<string, object?> provider,
        string path,
        List<string> warnings)
    {
        // OpenCode options: { apiKey, baseURL, headers, timeout } -> flat provider fields.
        if (TryGetKey(provider, "options", out var optionsKey))
        {
            if (provider[optionsKey] is Dictionary<string, object?> options)
            {
                ValidateStringField(options, "apiKey", $"providers.{name}.options.apiKey", path, warnings);
                ValidateStringField(options, "baseURL", $"providers.{name}.options.baseURL", path, warnings);
                ValidatePositiveLongField(options, "timeout", $"providers.{name}.options.timeout", path, warnings);

                if (GetStringValue(options, "apiKey") is { } optionApiKey && !HasNonNullKey(provider, "apiKey"))
                {
                    provider["apiKey"] = optionApiKey;
                }

                if (GetStringValue(options, "baseURL") is { } optionBaseUrl &&
                    !HasNonNullKey(provider, "baseURL") &&
                    !HasNonNullKey(provider, "baseUrl"))
                {
                    provider["baseUrl"] = optionBaseUrl;
                }

                if (TryGetLongValue(options, "timeout", out var optionTimeout) &&
                    optionTimeout > 0 &&
                    !HasNonNullKey(provider, "timeoutMs"))
                {
                    provider["timeoutMs"] = optionTimeout;
                }

                if (TryGetKey(options, "headers", out var optionHeadersKey) &&
                    options[optionHeadersKey] is Dictionary<string, object?> optionHeaders)
                {
                    var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (headerName, headerValue) in optionHeaders)
                    {
                        if (headerValue is string)
                        {
                            merged[headerName] = headerValue;
                        }
                    }

                    if (TryGetKey(provider, "headers", out var providerHeadersKey) &&
                        provider[providerHeadersKey] is Dictionary<string, object?> providerHeaders)
                    {
                        foreach (var (headerName, headerValue) in providerHeaders)
                        {
                            if (headerValue is string)
                            {
                                merged[headerName] = headerValue;
                            }
                        }
                    }

                    provider["headers"] = merged;
                }
            }
            else if (provider[optionsKey] is not null)
            {
                AddWarning(warnings, $"invalid providers.{name}.options in {path}: expected an object");
            }

            RemoveKey(provider, "options");
        }

        // Canonicalize baseURL / baseUrl into one `baseUrl` key.
        string? baseUrl = null;
        if (TryGetKey(provider, "baseURL", out var upperBaseKey) && provider[upperBaseKey] is string upperBase)
        {
            baseUrl = upperBase;
        }

        if (TryGetKey(provider, "baseUrl", out var lowerBaseKey) && provider[lowerBaseKey] is string lowerBase)
        {
            baseUrl ??= lowerBase;
        }

        var upperExists = TryGetKey(provider, "baseURL", out _);
        var lowerExists = TryGetKey(provider, "baseUrl", out _);
        if (upperExists)
        {
            RemoveKey(provider, "baseURL");
        }

        if (lowerExists)
        {
            RemoveKey(provider, "baseUrl");
        }

        if (baseUrl is not null)
        {
            provider["baseUrl"] = baseUrl;
        }

        ValidateStringField(provider, "api", $"providers.{name}.api", path, warnings);
        ValidateStringField(provider, "auth", $"providers.{name}.auth", path, warnings);
        ValidateStringField(provider, "apiKeyEnv", $"providers.{name}.apiKeyEnv", path, warnings);
        ValidateStringField(provider, "apiKey", $"providers.{name}.apiKey", path, warnings);
        ValidateStringField(provider, "promptCacheSessionHeader", $"providers.{name}.promptCacheSessionHeader", path, warnings);
        ValidateStringField(provider, "npm", $"providers.{name}.npm", path, warnings);
        ValidateStringField(provider, "name", $"providers.{name}.name", path, warnings);
        ValidatePositiveLongField(provider, "timeoutMs", $"providers.{name}.timeoutMs", path, warnings);

        if (TryGetKey(provider, "headers", out var headersKey) && provider[headersKey] is Dictionary<string, object?> headers)
        {
            var invalid = headers.Keys.Where(k => headers[k] is not string).ToArray();
            foreach (var key in invalid)
            {
                AddWarning(warnings, $"invalid providers.{name}.headers.{key} in {path}: expected string");
                headers.Remove(key);
            }
        }
        else if (TryGetKey(provider, "headers", out var headersKey2) && provider[headersKey2] is not null)
        {
            AddWarning(warnings, $"invalid providers.{name}.headers in {path}: expected an object");
            RemoveKey(provider, "headers");
        }

        // Nested OpenCode models: map or legacy array, hoisted into the top-level models table.
        if (TryGetKey(provider, "models", out var modelsKey))
        {
            var rawModels = provider[modelsKey];
            RemoveKey(provider, "models");
            if (rawModels is null)
            {
                return;
            }

            var entries = new List<(string Id, Dictionary<string, object?> Def)>();
            if (rawModels is Dictionary<string, object?> modelMap)
            {
                foreach (var (modelId, modelValue) in modelMap)
                {
                    if (string.IsNullOrWhiteSpace(modelId))
                    {
                        continue;
                    }

                    if (modelValue is Dictionary<string, object?> def)
                    {
                        entries.Add((modelId, def));
                    }
                    else if (modelValue is not null)
                    {
                        AddWarning(warnings, $"invalid providers.{name}.models.{modelId} in {path}: expected an object");
                    }
                }
            }
            else if (rawModels is List<object?> modelList)
            {
                foreach (var item in modelList)
                {
                    if (item is not Dictionary<string, object?> def)
                    {
                        if (item is not null)
                        {
                            AddWarning(warnings, $"invalid providers.{name}.models entry in {path}: expected an object");
                        }

                        continue;
                    }

                    var modelId = GetStringValue(def, "id");
                    RemoveKey(def, "id");
                    if (string.IsNullOrWhiteSpace(modelId))
                    {
                        AddWarning(warnings, $"invalid providers.{name}.models entry in {path}: missing id");
                        continue;
                    }

                    entries.Add((modelId!, def));
                }
            }
            else
            {
                AddWarning(warnings, $"invalid providers.{name}.models in {path}: expected map or array");
            }

            if (entries.Count == 0)
            {
                return;
            }

            if (!TryGetKey(tree, "models", out var topModelsKey) ||
                tree[topModelsKey] is not Dictionary<string, object?> topModels)
            {
                topModels = new Dictionary<string, object?>(StringComparer.Ordinal);
                SetKey(tree, "models", topModels);
            }

            foreach (var (modelId, def) in entries)
            {
                var fullId = modelId.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase)
                    ? modelId
                    : name + "/" + modelId;
                if (topModels.ContainsKey(fullId))
                {
                    continue; // explicit top-level wait model entry wins within the same layer
                }

                if (!HasNonNullKey(def, "provider"))
                {
                    def["provider"] = name;
                }

                topModels[fullId] = def;
            }
        }
    }

    private static void NormalizeModelsMap(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        if (!TryGetKey(tree, "models", out var modelsKey))
        {
            return;
        }

        if (tree[modelsKey] is null)
        {
            RemoveKey(tree, "models");
            return;
        }

        if (tree[modelsKey] is not Dictionary<string, object?> models)
        {
            AddWarning(warnings, $"invalid models in {path}: expected an object map");
            RemoveKey(tree, "models");
            return;
        }

        foreach (var (id, value) in models)
        {
            if (value is Dictionary<string, object?> model)
            {
                NormalizeModel(id, model, path, warnings);
            }
            else if (value is not null)
            {
                AddWarning(warnings, $"invalid models.{id} in {path}: expected an object");
            }
        }
    }

    private static void NormalizeModel(
        string id,
        Dictionary<string, object?> model,
        string path,
        List<string> warnings)
    {
        // OpenCode limit: { context, output } -> ContextWindow / MaxOutput.
        if (TryGetKey(model, "limit", out var limitKey))
        {
            if (model[limitKey] is Dictionary<string, object?> limit)
            {
                if (TryGetKey(limit, "context", out var contextKey) && limit[contextKey] is not null)
                {
                    if (TryGetLong(limit[contextKey], out var context) && context > 0)
                    {
                        if (!HasNonNullKey(model, "contextWindow"))
                        {
                            model["contextWindow"] = context;
                        }
                    }
                    else
                    {
                        AddWarning(warnings, $"invalid models.{id}.limit.context in {path}: expected positive integer");
                    }
                }

                if (TryGetKey(limit, "output", out var outputKey) && limit[outputKey] is not null)
                {
                    if (TryGetLong(limit[outputKey], out var output) && output > 0)
                    {
                        if (!HasNonNullKey(model, "maxOutput"))
                        {
                            model["maxOutput"] = output;
                        }
                    }
                    else
                    {
                        AddWarning(warnings, $"invalid models.{id}.limit.output in {path}: expected positive integer");
                    }
                }
            }
            else if (model[limitKey] is not null)
            {
                AddWarning(warnings, $"invalid models.{id}.limit in {path}: expected an object");
            }

            RemoveKey(model, "limit");
        }

        if (TryGetKey(model, "maxTokens", out var maxTokensKey))
        {
            if (model[maxTokensKey] is not null)
            {
                if (TryGetLong(model[maxTokensKey], out var maxTokens) && maxTokens > 0)
                {
                    if (!HasNonNullKey(model, "maxOutput"))
                    {
                        model["maxOutput"] = maxTokens;
                    }

                    AddWarning(warnings, $"models.{id}.maxTokens is deprecated, use limit.output (in {path})");
                }
                else
                {
                    AddWarning(warnings, $"invalid models.{id}.maxTokens in {path}: expected positive integer");
                }
            }

            RemoveKey(model, "maxTokens");
        }

        ValidatePositiveLongField(model, "contextWindow", $"models.{id}.contextWindow", path, warnings);
        ValidatePositiveLongField(model, "maxOutput", $"models.{id}.maxOutput", path, warnings);
        ValidateBoolField(model, "vision", $"models.{id}.vision", path, warnings);
        ValidateBoolField(model, "reasoning", $"models.{id}.reasoning", path, warnings);
        ValidateBoolField(model, "toolCall", $"models.{id}.toolCall", path, warnings);
        ValidateStringField(model, "name", $"models.{id}.name", path, warnings);
        ValidateStringField(model, "provider", $"models.{id}.provider", path, warnings);
        ValidateStringField(model, "api", $"models.{id}.api", path, warnings);

        if (TryGetKey(model, "variants", out var variantsKey))
        {
            if (model[variantsKey] is Dictionary<string, object?> variants)
            {
                foreach (var (variantName, variantValue) in variants)
                {
                    if (variantValue is not Dictionary<string, object?> variant)
                    {
                        if (variantValue is not null)
                        {
                            AddWarning(warnings, $"invalid models.{id}.variants.{variantName} in {path}: expected an object");
                        }

                        continue;
                    }

                    var label = $"models.{id}.variants.{variantName}";
                    ValidateStringField(variant, "effort", $"{label}.effort", path, warnings);
                    ValidateStringField(variant, "reasoningEffort", $"{label}.reasoningEffort", path, warnings);
                    ValidateStringField(variant, "verbosity", $"{label}.verbosity", path, warnings);
                    ValidateStringField(variant, "textVerbosity", $"{label}.textVerbosity", path, warnings);
                    ValidatePositiveLongField(variant, "thinkingBudget", $"{label}.thinkingBudget", path, warnings);
                    ValidateBoolField(variant, "disabled", $"{label}.disabled", path, warnings);
                }
            }
            else if (model[variantsKey] is not null)
            {
                AddWarning(warnings, $"invalid models.{id}.variants in {path}: expected an object");
                RemoveKey(model, "variants");
            }
        }

        if (TryGetKey(model, "options", out var optionsKey) && model[optionsKey] is not null and not Dictionary<string, object?>)
        {
            AddWarning(warnings, $"invalid models.{id}.options in {path}: expected an object");
            RemoveKey(model, "options");
        }

        if (TryGetKey(model, "compatibility", out var compatibilityKey))
        {
            if (model[compatibilityKey] is Dictionary<string, object?> compatibility)
            {
                var label = $"models.{id}.compatibility";
                foreach (var boolKey in ModelCompatibilityBoolKeys)
                {
                    ValidateBoolField(compatibility, boolKey, $"{label}.{boolKey}", path, warnings);
                }

                ValidateStringField(compatibility, "maxTokensField", $"{label}.maxTokensField", path, warnings);
                ValidateStringField(compatibility, "thinkingFormat", $"{label}.thinkingFormat", path, warnings);
            }
            else if (model[compatibilityKey] is not null)
            {
                AddWarning(warnings, $"invalid models.{id}.compatibility in {path}: expected an object");
                RemoveKey(model, "compatibility");
            }
        }
    }

    private static readonly string[] ModelCompatibilityBoolKeys =
    [
        "supportsStore", "supportsDeveloperRole", "supportsReasoningEffort",
        "supportsUsageInStreaming", "supportsStrictTools", "supportsToolChoice",
        "supportsTools", "supportsSystemMessage", "requiresToolsAfterSystem",
        "requiresAssistantAfterToolResult", "requiresReasoningContentOnAssistantMessages",
    ];

    // ------------------------------------------------------------------ agents normalization

    private static Dictionary<string, object?> ConvertAgentList(
        List<object?> list,
        string path,
        List<string> warnings)
    {
        AddWarning(warnings, $"agent array form is deprecated, use an agent map (in {path})");
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var item in list)
        {
            if (item is not Dictionary<string, object?> entry)
            {
                if (item is not null)
                {
                    AddWarning(warnings, $"invalid agent entry in {path}: expected an object");
                }

                continue;
            }

            var name = GetStringValue(entry, "name") ?? GetStringValue(entry, "id");
            RemoveKey(entry, "name");
            RemoveKey(entry, "id");
            if (string.IsNullOrWhiteSpace(name))
            {
                AddWarning(warnings, $"invalid agent entry in {path}: missing name");
                continue;
            }

            map[name!] = entry;
        }

        return map;
    }

    private static void NormalizeAgents(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        Dictionary<string, object?>? agents = null;

        if (TryGetKey(tree, "agents", out var legacyKey))
        {
            var legacyValue = tree[legacyKey];
            if (legacyValue is Dictionary<string, object?> legacyMap)
            {
                agents = legacyMap;
            }
            else if (legacyValue is List<object?> legacyList)
            {
                agents = ConvertAgentList(legacyList, path, warnings);
            }
            else if (legacyValue is not null)
            {
                AddWarning(warnings, $"invalid agents in {path}: expected an object map or array");
            }

            if (legacyValue is not null)
            {
                AddWarning(warnings, $"agents is deprecated, use agent (in {path})");
            }

            RemoveKey(tree, "agents");
        }

        if (TryGetKey(tree, "agent", out var agentKey))
        {
            var agentValue = tree[agentKey];
            Dictionary<string, object?>? incoming = null;
            if (agentValue is Dictionary<string, object?> agentMap)
            {
                incoming = agentMap;
            }
            else if (agentValue is List<object?> agentList)
            {
                incoming = ConvertAgentList(agentList, path, warnings);
            }
            else if (agentValue is not null)
            {
                AddWarning(warnings, $"invalid agent in {path}: expected an object map");
            }

            if (incoming is not null)
            {
                agents ??= new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (name, value) in incoming)
                {
                    agents[name] = value; // OpenCode `agent` wins over legacy `agents` in the same layer
                }
            }

            RemoveKey(tree, "agent");
        }

        if (agents is null)
        {
            return;
        }

        foreach (var (name, value) in agents)
        {
            if (value is Dictionary<string, object?> agent)
            {
                NormalizeAgent(name, agent, path, warnings);
            }
            else if (value is not null)
            {
                AddWarning(warnings, $"invalid agent.{name} in {path}: expected an object");
            }
        }

        SetKey(tree, "agents", agents);
    }

    private static void NormalizeAgent(
        string name,
        Dictionary<string, object?> agent,
        string path,
        List<string> warnings)
    {
        var hadLegacySystem = TryGetKey(agent, "system", out var systemKey) && agent[systemKey] is not null;
        if (TryGetKey(agent, "prompt", out var promptKey))
        {
            if (agent[promptKey] is string prompt)
            {
                SetKey(agent, "system", prompt);
            }
            else if (agent[promptKey] is not null)
            {
                AddWarning(warnings, $"invalid agent.{name}.prompt in {path}: expected string");
            }

            RemoveKey(agent, "prompt");
        }

        if (hadLegacySystem)
        {
            AddWarning(warnings, $"agent.{name}.system is deprecated, use prompt (in {path})");
        }

        var hadLegacyPermissions = TryGetKey(agent, "permissions", out var legacyPermissionsKey) &&
                                   agent[legacyPermissionsKey] is not null;
        if (TryGetKey(agent, "permission", out var permissionKey))
        {
            var converted = ConvertAgentPermissions(agent[permissionKey], name, path, warnings);
            RemoveKey(agent, "permission");
            if (converted is not null)
            {
                SetKey(agent, "permissions", converted);
            }
        }

        if (hadLegacyPermissions)
        {
            AddWarning(warnings, $"agent.{name}.permissions is deprecated, use permission (in {path})");
        }

        if (TryGetKey(agent, "tools", out var toolsKey) && agent[toolsKey] is not null)
        {
            var toolsValue = agent[toolsKey];
            if (toolsValue is Dictionary<string, object?> toolMap)
            {
                var switches = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (toolName, toolValue) in toolMap)
                {
                    if (toolValue is bool)
                    {
                        switches[NormalizeToolSwitchName(toolName)] = toolValue;
                    }
                    else if (toolValue is not null)
                    {
                        AddWarning(warnings, $"invalid agent.{name}.tools.{toolName} in {path}: expected boolean");
                    }
                }

                RemoveKey(agent, "tools");
                SetKey(agent, "toolSwitches", switches);
            }
            else if (toolsValue is List<object?> toolList)
            {
                var normalized = new List<object?>(toolList.Count);
                foreach (var tool in toolList)
                {
                    if (tool is string toolName)
                    {
                        normalized.Add(NormalizeToolSwitchName(toolName));
                    }
                    else if (tool is not null)
                    {
                        AddWarning(warnings, $"invalid agent.{name}.tools entry in {path}: expected string");
                    }
                }

                SetKey(agent, "tools", normalized);
            }
            else
            {
                AddWarning(warnings, $"invalid agent.{name}.tools in {path}: expected map or array");
                RemoveKey(agent, "tools");
            }
        }

        ValidateStringField(agent, "description", $"agent.{name}.description", path, warnings);
        ValidateStringField(agent, "mode", $"agent.{name}.mode", path, warnings);
        ValidateStringField(agent, "model", $"agent.{name}.model", path, warnings);
        ValidateStringField(agent, "variant", $"agent.{name}.variant", path, warnings);
        ValidateStringField(agent, "system", $"agent.{name}.system", path, warnings);
        ValidateDoubleField(agent, "temperature", $"agent.{name}.temperature", path, warnings);
        ValidateBoolField(agent, "hidden", $"agent.{name}.hidden", path, warnings);
        ValidateBoolField(agent, "disable", $"agent.{name}.disable", path, warnings);
    }

    /// <summary>OpenCode names the shell tool <c>bash</c>; WAIT's shell tool is <c>shell</c>.</summary>
    private static string NormalizeToolSwitchName(string name)
    {
        var trimmed = name.Trim();
        return trimmed.Equals("bash", StringComparison.OrdinalIgnoreCase) ? "shell" : trimmed;
    }

    private static List<object?>? ConvertAgentPermissions(
        object? value,
        string agentName,
        string path,
        List<string> warnings)
    {
        if (value is null)
        {
            return null;
        }

        if (value is List<object?> list)
        {
            var rules = new List<object?>(list.Count);
            foreach (var item in list)
            {
                if (item is not Dictionary<string, object?> ruleMap)
                {
                    if (item is not null)
                    {
                        AddWarning(warnings, $"invalid permission rule in agent.{agentName} ({path}): expected an object");
                    }

                    continue;
                }

                ValidateStringField(ruleMap, "action", $"agent.{agentName}.permission.action", path, warnings);
                ValidateStringField(ruleMap, "resource", $"agent.{agentName}.permission.resource", path, warnings);
                ValidateStringField(ruleMap, "effect", $"agent.{agentName}.permission.effect", path, warnings);
                rules.Add(ruleMap);
            }

            return rules;
        }

        if (value is Dictionary<string, object?> map)
        {
            // OpenCode shorthand: { "edit": "allow", "shell": { "git *": "allow" } }
            var rules = new List<object?>();
            foreach (var (action, ruleValue) in map)
            {
                if (ruleValue is string effect)
                {
                    rules.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["action"] = action,
                        ["resource"] = "*",
                        ["effect"] = effect,
                    });
                }
                else if (ruleValue is bool allowed)
                {
                    rules.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["action"] = action,
                        ["resource"] = "*",
                        ["effect"] = allowed ? "allow" : "deny",
                    });
                }
                else if (ruleValue is Dictionary<string, object?> patterns)
                {
                    foreach (var (resource, patternEffect) in patterns)
                    {
                        if (patternEffect is string patternEffectString)
                        {
                            rules.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["action"] = action,
                                ["resource"] = resource,
                                ["effect"] = patternEffectString,
                            });
                        }
                        else
                        {
                            AddWarning(warnings, $"invalid permission rule in agent.{agentName}.permission.{action}.{resource} ({path}): expected allow|ask|deny");
                        }
                    }
                }
                else
                {
                    AddWarning(warnings, $"invalid agent.{agentName}.permission.{action} in {path}: expected string, boolean, or pattern map");
                }
            }

            return rules;
        }

        AddWarning(warnings, $"invalid agent.{agentName}.permission in {path}: expected array of rules");
        return null;
    }

    // ------------------------------------------------------------------ commands normalization

    private static void NormalizeCommands(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        Dictionary<string, object?>? commandMap = null;

        if (TryGetKey(tree, "commands", out var commandsKey))
        {
            var value = tree[commandsKey];
            if (value is List<object?> list)
            {
                var normalized = new List<object?>(list.Count);
                foreach (var item in list)
                {
                    if (item is string)
                    {
                        normalized.Add(item);
                    }
                    else if (item is not null)
                    {
                        AddWarning(warnings, $"invalid commands entry in {path}: expected string directory");
                    }
                }

                SetKey(tree, "commands", normalized);
                AddWarning(warnings, $"commands (array) is deprecated, use command map (in {path})");
            }
            else if (value is Dictionary<string, object?> map)
            {
                commandMap = map;
                RemoveKey(tree, "commands");
                AddWarning(warnings, $"commands (map) is deprecated, use command (in {path})");
            }
            else if (value is not null)
            {
                AddWarning(warnings, $"invalid commands in {path}: expected array or map");
                RemoveKey(tree, "commands");
            }
        }

        if (TryGetKey(tree, "command", out var commandKey))
        {
            var value = tree[commandKey];
            if (value is Dictionary<string, object?> map)
            {
                if (commandMap is null)
                {
                    commandMap = map;
                }
                else
                {
                    foreach (var (name, def) in map)
                    {
                        commandMap[name] = def; // OpenCode `command` wins over legacy `commands` map
                    }
                }
            }
            else if (value is not null)
            {
                AddWarning(warnings, $"invalid command in {path}: expected an object map");
                RemoveKey(tree, "command");
            }
        }

        if (commandMap is null)
        {
            return;
        }

        foreach (var (name, value) in commandMap.ToArray())
        {
            if (value is not Dictionary<string, object?> def)
            {
                if (value is not null)
                {
                    AddWarning(warnings, $"invalid command.{name} in {path}: expected an object");
                }

                commandMap.Remove(name);
                continue;
            }

            ValidateStringField(def, "template", $"command.{name}.template", path, warnings);
            if (!HasNonNullKey(def, "template"))
            {
                AddWarning(warnings, $"invalid command.{name} in {path}: missing template");
                commandMap.Remove(name);
                continue;
            }

            ValidateStringField(def, "description", $"command.{name}.description", path, warnings);
            ValidateStringField(def, "agent", $"command.{name}.agent", path, warnings);
            ValidateStringField(def, "model", $"command.{name}.model", path, warnings);
            ValidateBoolField(def, "subtask", $"command.{name}.subtask", path, warnings);
        }

        SetKey(tree, "command", commandMap);
    }

    // ------------------------------------------------------------------ skills normalization

    private static Dictionary<string, object?>? NormalizeSkillEntryValue(
        string name,
        object? value,
        string path,
        List<string> warnings)
    {
        if (value is bool disabled)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal) { ["disable"] = disabled };
        }

        if (value is Dictionary<string, object?> entry)
        {
            ValidateBoolField(entry, "disable", $"skills.{name}.disable", path, warnings);
            ValidateBoolField(entry, "enabled", $"skills.{name}.enabled", path, warnings);
            return entry;
        }

        if (value is not null)
        {
            AddWarning(warnings, $"invalid skills.{name} in {path}: expected boolean or object");
        }

        return null;
    }

    private static void MergeSkillEntry(
        Dictionary<string, object?> entries,
        string name,
        Dictionary<string, object?>? entry,
        bool overwrite)
    {
        if (entry is null)
        {
            return;
        }

        if (!overwrite && entries.ContainsKey(name))
        {
            return;
        }

        entries[name] = entry;
    }

    private static void NormalizeSkills(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        Dictionary<string, object?>? entries = null;

        // Top-level `skill.<name>.disable` alias.
        if (TryGetKey(tree, "skill", out var skillAliasKey))
        {
            var aliasValue = tree[skillAliasKey];
            if (aliasValue is Dictionary<string, object?> aliasMap)
            {
                entries = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (name, value) in aliasMap)
                {
                    MergeSkillEntry(entries, name, NormalizeSkillEntryValue(name, value, path, warnings), overwrite: true);
                }
            }
            else if (aliasValue is not null)
            {
                AddWarning(warnings, $"invalid skill in {path}: expected an object map");
            }

            RemoveKey(tree, "skill");
        }

        if (TryGetKey(tree, "skills", out var skillsKey))
        {
            var value = tree[skillsKey];
            if (value is List<object?> legacyList)
            {
                var normalized = new List<object?>(legacyList.Count);
                foreach (var item in legacyList)
                {
                    if (item is string)
                    {
                        normalized.Add(item);
                    }
                    else if (item is not null)
                    {
                        AddWarning(warnings, $"invalid skills entry in {path}: expected string directory");
                    }
                }

                SetKey(tree, "skills", normalized);
                AddWarning(warnings, $"skills (array) is deprecated, use skills.paths (in {path})");
            }
            else if (value is Dictionary<string, object?> obj)
            {
                var options = new Dictionary<string, object?>(StringComparer.Ordinal);
                var paths = new List<object?>();
                var hasPaths = false;

                foreach (var (key, item) in obj)
                {
                    if (key.Equals("paths", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPaths = true;
                        if (item is List<object?> pathList)
                        {
                            foreach (var pathItem in pathList)
                            {
                                if (pathItem is string)
                                {
                                    paths.Add(pathItem);
                                }
                                else if (pathItem is not null)
                                {
                                    AddWarning(warnings, $"invalid skills.paths entry in {path}: expected string");
                                }
                            }
                        }
                        else if (item is string singlePath)
                        {
                            paths.Add(singlePath);
                        }
                        else if (item is not null)
                        {
                            AddWarning(warnings, $"invalid skills.paths in {path}: expected array of strings");
                        }
                    }
                    else if (key.Equals("disable", StringComparison.OrdinalIgnoreCase))
                    {
                        if (item is bool disable)
                        {
                            options["disable"] = disable;
                        }
                        else if (item is not null)
                        {
                            AddWarning(warnings, $"invalid skills.disable in {path}: expected boolean");
                        }
                    }
                    else if (key.Equals("enabled", StringComparison.OrdinalIgnoreCase))
                    {
                        if (item is List<object?> enabledList)
                        {
                            var normalizedEnabled = new List<object?>();
                            foreach (var enabledItem in enabledList)
                            {
                                if (enabledItem is string)
                                {
                                    normalizedEnabled.Add(enabledItem);
                                }
                                else if (enabledItem is not null)
                                {
                                    AddWarning(warnings, $"invalid skills.enabled entry in {path}: expected string");
                                }
                            }

                            options["enabled"] = normalizedEnabled;
                        }
                        else if (item is not null)
                        {
                            AddWarning(warnings, $"invalid skills.enabled in {path}: expected array of strings");
                        }
                    }
                    else
                    {
                        var entry = NormalizeSkillEntryValue(key, item, path, warnings);
                        if (entry is not null)
                        {
                            entries ??= new Dictionary<string, object?>(StringComparer.Ordinal);
                            entries[key] = entry; // skills map entries win over top-level skill.* alias
                        }
                    }
                }

                if (hasPaths)
                {
                    SetKey(tree, "skills", paths);
                }
                else
                {
                    RemoveKey(tree, "skills");
                }

                if (options.Count > 0)
                {
                    if (TryGetKey(tree, "skillsOptions", out var existingOptionsKey) &&
                        tree[existingOptionsKey] is Dictionary<string, object?> existingOptions)
                    {
                        foreach (var (optionKey, optionValue) in options)
                        {
                            existingOptions[optionKey] = optionValue;
                        }

                        SetKey(tree, "skillsOptions", existingOptions);
                    }
                    else
                    {
                        SetKey(tree, "skillsOptions", options);
                    }
                }
            }
            else if (value is not null)
            {
                AddWarning(warnings, $"invalid skills in {path}: expected array or object");
                RemoveKey(tree, "skills");
            }
        }

        if (entries is { Count: > 0 })
        {
            if (TryGetKey(tree, "skillsOptions", out var optionsKey) &&
                tree[optionsKey] is Dictionary<string, object?> optionsMap)
            {
                if (TryGetKey(optionsMap, "entries", out var existingEntriesKey) &&
                    optionsMap[existingEntriesKey] is Dictionary<string, object?> existingEntries)
                {
                    foreach (var (name, entry) in entries)
                    {
                        if (!existingEntries.ContainsKey(name))
                        {
                            existingEntries[name] = entry;
                        }
                    }

                    optionsMap["entries"] = existingEntries;
                }
                else
                {
                    optionsMap["entries"] = entries;
                }

                SetKey(tree, "skillsOptions", optionsMap);
            }
            else
            {
                SetKey(tree, "skillsOptions", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["entries"] = entries,
                });
            }
        }
    }

    // ------------------------------------------------------------------ instructions normalization

    private static void NormalizeInstructions(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        if (!TryGetKey(tree, "instructions", out var key))
        {
            return;
        }

        var value = tree[key];
        if (value is null)
        {
            return;
        }

        if (value is string single)
        {
            SetKey(tree, "instructions", new List<object?> { single });
            return;
        }

        if (value is List<object?> list)
        {
            var normalized = new List<object?>(list.Count);
            foreach (var item in list)
            {
                if (item is string text)
                {
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        normalized.Add(text);
                    }
                }
                else if (item is not null)
                {
                    AddWarning(warnings, $"invalid instructions entry in {path}: expected string");
                }
            }

            SetKey(tree, "instructions", normalized);
            return;
        }

        AddWarning(warnings, $"invalid instructions in {path}: expected array of strings");
        RemoveKey(tree, "instructions");
    }
}
