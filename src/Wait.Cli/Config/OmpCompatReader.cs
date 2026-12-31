using System.Globalization;
using System.Text.Json;
using Wait.Cli.Protocol;

namespace Wait.Cli.Config;

public sealed record CompatProviderConfig(
    string Name,
    string DefaultApi,
    string? BaseUrl,
    string? Auth,
    string? PromptCacheSessionHeader,
    int? FallbackImageCountBudget);

public sealed record CompatModelConfig(
    string FullId,
    string Provider,
    string RawId,
    string Api,
    string Name,
    long ContextWindow,
    long MaxTokens,
    bool Vision,
    bool Reasoning,
    IReadOnlyList<string> ThinkingEfforts);

public sealed record OmpCompatSnapshot(
    string? AgentDir,
    string? DefaultModelId,
    IReadOnlyList<CompatProviderConfig> Providers,
    IReadOnlyList<CompatModelConfig> Models,
    IReadOnlyDictionary<string, OmpMcpEntry> McpServers);

/// <summary>
/// Read-only, zero-reflection compatibility reader for ~/.omp/agent/{models.yml,config.yml,mcp.json}.
/// WAIT never writes back to ~/.omp/agent/ so it never collides with Magpie.
/// </summary>
public static class OmpCompatReader
{
    public static string? ResolveAgentDir(string? explicitAgentDir = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitAgentDir))
        {
            return explicitAgentDir;
        }

        var envDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return envDir.Trim();
        }

        var profile = Environment.GetEnvironmentVariable("OMP_PROFILE")
            ?? Environment.GetEnvironmentVariable("PI_PROFILE");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            return null;
        }

        return !string.IsNullOrWhiteSpace(profile)
            ? Path.Combine(home, ".omp", "profiles", profile.Trim(), "agent")
            : Path.Combine(home, ".omp", "agent");
    }

    public static OmpCompatSnapshot Load(string? explicitAgentDir = null)
    {
        var dir = ResolveAgentDir(explicitAgentDir);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return new OmpCompatSnapshot(dir, null, [], [], new Dictionary<string, OmpMcpEntry>());
        }

        var defaultModel = ReadDefaultModelFromConfig(dir);
        var (providers, models) = ReadModelsYaml(dir);
        var mcpServers = ReadMcpJson(dir);

        return new OmpCompatSnapshot(dir, defaultModel, providers, models, mcpServers);
    }

    public static string? ParseDefaultModelFromConfigYaml(string yamlText)
    {
        var inModelRoles = false;
        var modelRolesIndent = -1;

        foreach (var rawLine in yamlText.AsSpan().EnumerateLines())
        {
            var line = StripTrailingComment(rawLine);
            if (IsBlankOrComment(line))
            {
                continue;
            }

            var indent = CountLeadingSpaces(line);
            var trimmed = line[indent..];

            if (inModelRoles && indent <= modelRolesIndent)
            {
                inModelRoles = false;
            }

            if (!inModelRoles)
            {
                if (trimmed.SequenceEqual("modelRoles:"))
                {
                    inModelRoles = true;
                    modelRolesIndent = indent;
                }

                continue;
            }

            if (TrySplitKeyValue(trimmed, out var key, out var val) && key.Equals("default", StringComparison.Ordinal))
            {
                var unquoted = UnquoteScalar(val);
                return string.IsNullOrWhiteSpace(unquoted) ? null : unquoted;
            }
        }

        return null;
    }

    public static (List<CompatProviderConfig> Providers, List<CompatModelConfig> Models) ParseModelsYaml(string yamlText)
    {
        var providers = new List<CompatProviderConfig>();
        var models = new List<CompatModelConfig>();

        var inProviders = false;
        var providersIndent = -1;

        string? curProvider = null;
        var curProviderIndent = -1;
        var providerApi = "openai-completions";
        string? providerBaseUrl = null;
        string? providerAuth = null;
        string? providerCacheHeader = null;
        int? providerImageBudget = null;

        var inCompat = false;
        var compatIndent = -1;

        var inModels = false;
        var modelsIndent = -1;

        ModelBuilder? curModel = null;
        var curModelItemIndent = -1;
        var inInputList = false;
        var inputIndent = -1;
        var inThinking = false;
        var thinkingIndent = -1;
        var inEfforts = false;
        var effortsIndent = -1;

        void FlushModel()
        {
            if (curModel is not null && curProvider is not null && !string.IsNullOrWhiteSpace(curModel.Id))
            {
                models.Add(curModel.Build(curProvider, providerApi));
            }

            curModel = null;
            inInputList = false;
            inThinking = false;
            inEfforts = false;
        }

        void FlushProvider()
        {
            FlushModel();
            if (curProvider is not null)
            {
                providers.Add(new CompatProviderConfig(
                    curProvider,
                    providerApi,
                    providerBaseUrl,
                    providerAuth,
                    providerCacheHeader,
                    providerImageBudget));
            }

            curProvider = null;
            providerApi = "openai-completions";
            providerBaseUrl = null;
            providerAuth = null;
            providerCacheHeader = null;
            providerImageBudget = null;
            inCompat = false;
            inModels = false;
        }

        foreach (var rawLine in yamlText.AsSpan().EnumerateLines())
        {
            var line = StripTrailingComment(rawLine);
            if (IsBlankOrComment(line))
            {
                continue;
            }

            var indent = CountLeadingSpaces(line);
            var trimmed = line[indent..];

            if (inProviders && indent <= providersIndent)
            {
                FlushProvider();
                inProviders = false;
            }

            if (!inProviders)
            {
                if (trimmed.SequenceEqual("providers:"))
                {
                    inProviders = true;
                    providersIndent = indent;
                }

                continue;
            }

            if (curProvider is not null && indent <= curProviderIndent)
            {
                FlushProvider();
            }

            if (curProvider is null)
            {
                if (TrySplitKeyValue(trimmed, out var pName, out var pVal) && string.IsNullOrEmpty(pVal))
                {
                    curProvider = pName;
                    curProviderIndent = indent;
                }

                continue;
            }

            if (inCompat && indent <= compatIndent)
            {
                inCompat = false;
            }

            if (inModels && indent <= modelsIndent)
            {
                FlushModel();
                inModels = false;
            }

            if (inCompat)
            {
                if (TrySplitKeyValue(trimmed, out var ck, out var cv) &&
                    ck.Equals("promptCacheSessionHeader", StringComparison.Ordinal))
                {
                    providerCacheHeader = UnquoteScalar(cv);
                }

                continue;
            }

            if (!inModels)
            {
                if (TrySplitKeyValue(trimmed, out var pk, out var pv))
                {
                    var scalar = UnquoteScalar(pv);
                    switch (pk)
                    {
                        case "api":
                            if (!string.IsNullOrWhiteSpace(scalar)) providerApi = scalar;
                            break;
                        case "baseUrl":
                            providerBaseUrl = scalar;
                            break;
                        case "auth":
                            providerAuth = scalar;
                            break;
                        case "fallbackImageCountBudget":
                            if (int.TryParse(scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b))
                                providerImageBudget = b;
                            break;
                        case "compat":
                            inCompat = true;
                            compatIndent = indent;
                            break;
                        case "models":
                            inModels = true;
                            modelsIndent = indent;
                            break;
                    }
                }

                continue;
            }

            // Inside provider's models sequence.
            if (inEfforts && indent <= effortsIndent)
            {
                inEfforts = false;
            }

            if (inThinking && indent <= thinkingIndent)
            {
                inThinking = false;
                inEfforts = false;
            }

            if (inInputList && indent <= inputIndent)
            {
                inInputList = false;
            }

            // New model list item starts at curModelItemIndent (or first `- ` seen inside models).
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) &&
                !inInputList && !inEfforts &&
                (curModel is null || indent <= curModelItemIndent))
            {
                FlushModel();
                curModel = new ModelBuilder();
                curModelItemIndent = indent;

                var afterDash = trimmed[2..].TrimStart();
                if (TrySplitKeyValue(afterDash, out var mk, out var mv))
                {
                    ApplyModelField(curModel, mk, mv, indent + 2, ref inInputList, ref inputIndent, ref inThinking, ref thinkingIndent);
                }

                continue;
            }

            if (curModel is null)
            {
                continue;
            }

            if (inInputList)
            {
                if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    var item = UnquoteScalar(trimmed[2..].Trim().ToString());
                    if (item.Equals("image", StringComparison.OrdinalIgnoreCase))
                    {
                        curModel.Vision = true;
                    }
                }

                continue;
            }

            if (inEfforts)
            {
                if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    var effort = UnquoteScalar(trimmed[2..].Trim().ToString());
                    if (!string.IsNullOrWhiteSpace(effort))
                    {
                        curModel.Efforts.Add(effort);
                    }
                }

                continue;
            }

            if (inThinking)
            {
                if (TrySplitKeyValue(trimmed, out var tk, out var tv) && tk.Equals("efforts", StringComparison.Ordinal))
                {
                    if (tv.StartsWith('[') && tv.EndsWith(']'))
                    {
                        foreach (var effort in ParseFlowList(tv))
                        {
                            if (!string.IsNullOrWhiteSpace(effort))
                            {
                                curModel.Efforts.Add(effort);
                            }
                        }
                    }
                    else
                    {
                        inEfforts = true;
                        effortsIndent = indent;
                    }
                }

                continue;
            }

            if (TrySplitKeyValue(trimmed, out var fieldKey, out var fieldVal))
            {
                ApplyModelField(curModel, fieldKey, fieldVal, indent, ref inInputList, ref inputIndent, ref inThinking, ref thinkingIndent);
            }
        }

        FlushProvider();
        return (providers, models);
    }

    private static void ApplyModelField(
        ModelBuilder model,
        string key,
        string rawVal,
        int indent,
        ref bool inInputList,
        ref int inputIndent,
        ref bool inThinking,
        ref int thinkingIndent)
    {
        var scalar = UnquoteScalar(rawVal);
        switch (key)
        {
            case "id":
                model.Id = scalar;
                break;
            case "api":
                if (!string.IsNullOrWhiteSpace(scalar)) model.Api = scalar;
                break;
            case "name":
                model.Name = scalar;
                break;
            case "contextWindow":
                if (long.TryParse(scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cw))
                    model.ContextWindow = cw;
                break;
            case "maxTokens":
                if (long.TryParse(scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mt))
                    model.MaxTokens = mt;
                break;
            case "reasoning":
                model.Reasoning = scalar.Equals("true", StringComparison.OrdinalIgnoreCase);
                break;
            case "input":
                if (rawVal.StartsWith('[') && rawVal.EndsWith(']'))
                {
                    foreach (var item in ParseFlowList(rawVal))
                    {
                        if (item.Equals("image", StringComparison.OrdinalIgnoreCase))
                        {
                            model.Vision = true;
                        }
                    }
                }
                else
                {
                    inInputList = true;
                    inputIndent = indent;
                }

                break;
            case "thinking":
                if (rawVal.StartsWith('{') && rawVal.EndsWith('}'))
                {
                    ParseThinkingFlowMap(model, rawVal);
                }
                else
                {
                    inThinking = true;
                    thinkingIndent = indent;
                }

                break;
        }
    }

    private static void ParseThinkingFlowMap(ModelBuilder model, string rawVal)
    {
        var inner = rawVal[1..^1];
        var marker = inner.IndexOf("efforts", StringComparison.Ordinal);
        if (marker < 0)
        {
            return;
        }

        var colon = inner.IndexOf(':', marker + "efforts".Length);
        if (colon < 0)
        {
            return;
        }

        var start = inner.IndexOf('[', colon + 1);
        var end = start >= 0 ? inner.IndexOf(']', start + 1) : -1;
        if (start < 0 || end < 0)
        {
            return;
        }

        foreach (var effort in ParseFlowList(inner[start..(end + 1)]))
        {
            if (!string.IsNullOrWhiteSpace(effort))
            {
                model.Efforts.Add(effort);
            }
        }
    }

    private static List<string> ParseFlowList(string text)
    {
        var list = new List<string>();
        var inner = text.Trim();
        if (inner.Length >= 2 && inner[0] == '[' && inner[^1] == ']')
        {
            inner = inner[1..^1];
        }

        foreach (var part in inner.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var item = UnquoteScalar(part.Trim());
            if (item.Length > 0)
            {
                list.Add(item);
            }
        }

        return list;
    }

    private const long MaxCompatFileBytes = 4 * 1024 * 1024;

    private static string? TryReadCompatFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxCompatFileBytes)
            {
                return null;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            return text.Length > MaxCompatFileBytes ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static ReadOnlySpan<char> StripTrailingComment(ReadOnlySpan<char> line)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
            }
            else if (c == '"' && !inSingle && (i == 0 || line[i - 1] != '\\'))
            {
                inDouble = !inDouble;
            }
            else if (c == '#' && !inSingle && !inDouble && (i == 0 || char.IsWhiteSpace(line[i - 1])))
            {
                return line[..i].TrimEnd();
            }
        }

        return line;
    }

    private static readonly string[] ConfigFileNames = ["config.yml", "config.yaml"];
    private static readonly string[] ModelsFileNames = ["models.yml", "models.yaml"];
    private static readonly string[] McpFileNames = ["mcp.json", ".mcp.json"];

    private static string? ReadDefaultModelFromConfig(string dir)
    {
        foreach (var name in ConfigFileNames)
        {
            var text = TryReadCompatFile(Path.Combine(dir, name));
            if (text is not null)
            {
                return ParseDefaultModelFromConfigYaml(text);
            }
        }

        return null;
    }

    private static (List<CompatProviderConfig> Providers, List<CompatModelConfig> Models) ReadModelsYaml(string dir)
    {
        foreach (var name in ModelsFileNames)
        {
            var text = TryReadCompatFile(Path.Combine(dir, name));
            if (text is not null)
            {
                return ParseModelsYaml(text);
            }
        }

        return ([], []);
    }

    private static Dictionary<string, OmpMcpEntry> ReadMcpJson(string dir)
    {
        foreach (var name in McpFileNames)
        {
            var text = TryReadCompatFile(Path.Combine(dir, name));
            if (text is null)
            {
                continue;
            }

            try
            {
                var parsed = JsonSerializer.Deserialize(text, AcpJsonContext.Default.OmpMcpFile);
                if (parsed?.McpServers is not null)
                {
                    return parsed.McpServers;
                }
            }
            catch
            {
                // Best-effort read-only compatibility input.
            }
        }

        return new Dictionary<string, OmpMcpEntry>();
    }

    private static bool IsBlankOrComment(ReadOnlySpan<char> line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == ' ' || ch == '\t') continue;
            return ch == '#';
        }

        return true;
    }

    private static int CountLeadingSpaces(ReadOnlySpan<char> line)
    {
        var count = 0;
        while (count < line.Length && line[count] == ' ')
        {
            count++;
        }

        return count;
    }

    private static bool TrySplitKeyValue(ReadOnlySpan<char> span, out string key, out string value)
    {
        var colon = span.IndexOf(':');
        if (colon <= 0)
        {
            key = string.Empty;
            value = string.Empty;
            return false;
        }

        // YAML key:value requires ':' at end-of-line or followed by whitespace.
        if (colon + 1 < span.Length && span[colon + 1] != ' ' && span[colon + 1] != '\t')
        {
            key = string.Empty;
            value = string.Empty;
            return false;
        }

        key = span[..colon].Trim().ToString();
        value = colon + 1 < span.Length ? span[(colon + 1)..].Trim().ToString() : string.Empty;
        return key.Length > 0;
    }

    private static string UnquoteScalar(ReadOnlySpan<char> raw)
    {
        if (raw.Length >= 2)
        {
            if ((raw[0] == '"' && raw[^1] == '"') || (raw[0] == '\'' && raw[^1] == '\''))
            {
                return raw[1..^1].ToString();
            }
        }

        return raw.ToString();
    }

    private sealed class ModelBuilder
    {
        public string Id { get; set; } = string.Empty;
        public string? Api { get; set; }
        public string? Name { get; set; }
        public long ContextWindow { get; set; } = 200_000;
        public long MaxTokens { get; set; } = 16_000;
        public bool Vision { get; set; }
        public bool Reasoning { get; set; }
        public List<string> Efforts { get; } = [];

        public CompatModelConfig Build(string provider, string defaultApi) => new(
            FullId: $"{provider}/{Id}",
            Provider: provider,
            RawId: Id,
            Api: Api ?? defaultApi,
            Name: string.IsNullOrWhiteSpace(Name) ? Id : Name,
            ContextWindow: ContextWindow,
            MaxTokens: MaxTokens,
            Vision: Vision,
            Reasoning: Reasoning,
            ThinkingEfforts: Efforts.ToArray());
    }
}
