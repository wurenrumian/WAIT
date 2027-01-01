using Wait.Cli.Config;
using Wait.Cli.Protocol;

namespace Wait.Cli.Session;

/// <summary>A resolved ACP model selection: a base model or one of its configured variants.</summary>
internal sealed record ModelChoice(ResolvedModel Model, string? VariantName, ModelVariantConfig? Variant)
{
    public string AcpId => ModelSelection.AcpId(Model, VariantName);

    /// <summary>Reasoning effort applied to model requests for this selection (null for the base model).</summary>
    public string? Effort => ModelSelection.VariantEffort(Variant);
}

/// <summary>
/// Projects configured OpenCode model variants onto the ACP model list. Variants with an
/// <c>effort</c>/<c>reasoningEffort</c> preset become extra selectable models with id
/// <c>&lt;model&gt;:&lt;variant&gt;</c>; selecting one applies that effort to model requests.
/// Disabled variants and variants without an effort preset are not advertised (verbosity /
/// thinkingBudget remain parsed-only, see docs/config-spec.md).
/// </summary>
internal static class ModelSelection
{
    public const char VariantSeparator = ':';

    public static string AcpId(ResolvedModel model, string? variantName) =>
        string.IsNullOrEmpty(variantName) ? model.Id : model.Id + VariantSeparator + variantName;

    public static string? VariantEffort(ModelVariantConfig? variant)
    {
        if (variant is null)
        {
            return null;
        }

        var effort = variant.Effort ?? variant.ReasoningEffort;
        return string.IsNullOrWhiteSpace(effort) ? null : effort.Trim();
    }

    public static List<AcpModelInfo> BuildAvailableModels(ModelCatalog catalog)
    {
        var result = new List<AcpModelInfo>();
        foreach (var model in catalog.Models)
        {
            result.Add(new AcpModelInfo(model.Id, model.Name, $"{model.Api} · {model.ContextWindow / 1000}k"));
            if (model.Variants is not { Count: > 0 })
            {
                continue;
            }

            foreach (var (variantName, variant) in model.Variants)
            {
                if (variant is null || variant.Disabled == true)
                {
                    continue;
                }

                var effort = VariantEffort(variant);
                if (effort is null)
                {
                    continue;
                }

                result.Add(new AcpModelInfo(
                    AcpId(model, variantName),
                    $"{model.Name} ({variantName})",
                    $"{model.Api} · {model.ContextWindow / 1000}k · {variantName} · effort {effort}"));
            }
        }

        return result;
    }

    public static bool TryResolve(ModelCatalog catalog, string? selector, out ModelChoice? choice)
    {
        choice = null;
        if (string.IsNullOrWhiteSpace(selector))
        {
            return false;
        }

        var trimmed = selector.Trim();
        var separator = trimmed.LastIndexOf(VariantSeparator);
        if (separator > 0 && separator < trimmed.Length - 1)
        {
            var baseSelector = trimmed[..separator];
            var variantName = trimmed[(separator + 1)..];
            var baseModel = catalog.Find(baseSelector);
            if (baseModel?.Variants is { Count: > 0 } variants)
            {
                foreach (var (key, variant) in variants)
                {
                    if (key.Equals(variantName, StringComparison.OrdinalIgnoreCase) &&
                        variant is not null &&
                        variant.Disabled != true)
                    {
                        choice = new ModelChoice(baseModel, key, variant);
                        return true;
                    }
                }
            }
        }

        var match = catalog.Find(trimmed);
        if (match is null)
        {
            return false;
        }

        choice = new ModelChoice(match, null, null);
        return true;
    }

    /// <summary>
    /// Resolves the model selection for a session open. Order: saved session model (base or
    /// <c>model:variant</c>) → default model with the active agent's default <c>variant</c> →
    /// default model → null when nothing is configured.
    /// </summary>
    public static ModelChoice? ResolveInitial(ModelCatalog catalog, WaitConfig config, string? storedModelId)
    {
        if (!string.IsNullOrWhiteSpace(storedModelId))
        {
            if (TryResolve(catalog, storedModelId, out var stored))
            {
                return stored;
            }

            // The saved variant (or model) may have been removed from config: try the base model.
            var separator = storedModelId.LastIndexOf(VariantSeparator);
            if (separator > 0 && TryResolve(catalog, storedModelId[..separator], out var baseChoice))
            {
                return baseChoice;
            }
        }

        var defaultModelId = catalog.DefaultModelId;
        if (!string.IsNullOrWhiteSpace(defaultModelId))
        {
            var activeAgent = ConfigLoader.FindActiveAgent(config);
            if (activeAgent?.Variant is { } agentVariant && !string.IsNullOrWhiteSpace(agentVariant))
            {
                var withAgentVariant = defaultModelId + VariantSeparator + agentVariant.Trim();
                if (TryResolve(catalog, withAgentVariant, out var variantChoice))
                {
                    return variantChoice;
                }
            }

            if (TryResolve(catalog, defaultModelId, out var defaultChoice))
            {
                return defaultChoice;
            }
        }

        return null;
    }
}
