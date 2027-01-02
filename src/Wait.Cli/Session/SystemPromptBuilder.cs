using System.Runtime.InteropServices;
using Wait.Cli.Config;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;

namespace Wait.Cli.Session;

/// <summary>
/// Builds the session system prompt: renders the bundled template (or an agent/SYSTEM.md/SYSTEM_TEMPLATE.md
/// override) and appends the trailing &lt;project-context&gt; block with workstation info, instruction
/// files and the append prompt. A single static prefix stays first so prompt caches share it across sessions.
/// </summary>
public static class SystemPromptBuilder
{
    private static readonly IReadOnlyList<string> DefaultTools =
    [
        "read",
        "write",
        "edit",
        "glob",
        "grep",
        "shell",
        "webfetch",
        "websearch",
    ];

    private static readonly IReadOnlyList<string> InternalUrls =
    [
        "local://<N>.log — overflow log for truncated tool output (read with `read`, path: \"local://<N>.log\").",
        "skill://<name> — full SKILL.md body for a listed skill (read with `read`; disclose details progressively).",
        "wait://session/current or wait://session/<id> — read-only session transcript (`read`; `grep` accepts it too).",
    ];

    public static string Build(
        WaitConfig config,
        string cwd,
        ShellPlan shell,
        IReadOnlyList<SkillInfo> skills,
        IReadOnlyList<string> mcpServers,
        IReadOnlyList<CommandInfo>? commands = null,
        Action<string>? onWarning = null,
        IReadOnlyList<string>? tools = null,
        string? userHome = null,
        bool mcpDeferred = false,
        bool untrustedProject = false)
    {
        config ??= new WaitConfig();
        cwd ??= string.Empty;
        var shellKind = string.IsNullOrWhiteSpace(shell?.Kind) ? "auto" : shell!.Kind;
        var sources = SystemPromptSources.Discover(config, cwd, userHome, onWarning, untrustedProject);
        var data = BuildData(config, cwd, shellKind, ShellSyntax(shellKind), skills, mcpServers, commands, tools, sources, mcpDeferred);

        var agentSystem = ResolveAgentSystem(config);
        var customPrompt = !string.IsNullOrWhiteSpace(agentSystem)
            ? agentSystem!.Trim()
            : sources.LiteralSystemPrompt;

        string basePrompt;
        if (!string.IsNullOrWhiteSpace(customPrompt))
        {
            data["customPrompt"] = customPrompt;
            basePrompt = PromptTemplate.Render(PromptTemplate.LoadBundled("custom-system-prompt"), data);
        }
        else
        {
            basePrompt = RenderBasePrompt(sources.TemplateSystemPrompt, data, onWarning);
        }

        var projectPrompt = PromptTemplate.Render(PromptTemplate.LoadBundled("project-prompt"), data);
        return PromptTemplate.NormalizeLayout(basePrompt + "\n\n" + projectPrompt);
    }

    private static string RenderBasePrompt(
        string? userTemplate,
        Dictionary<string, object?> data,
        Action<string>? onWarning)
    {
        if (!string.IsNullOrWhiteSpace(userTemplate))
        {
            try
            {
                var rendered = PromptTemplate.Render(userTemplate!, data, lenient: true);
                if (!string.IsNullOrWhiteSpace(rendered))
                {
                    return rendered;
                }

                onWarning?.Invoke("system prompt template rendered empty; using the bundled prompt");
            }
            catch (PromptTemplateException ex)
            {
                onWarning?.Invoke($"system prompt template failed ({ex.Message}); using the bundled prompt");
            }
        }

        return PromptTemplate.Render(PromptTemplate.LoadBundled("system-prompt"), data);
    }

    private static Dictionary<string, object?> BuildData(
        WaitConfig config,
        string cwd,
        string shellKind,
        string shellSyntax,
        IReadOnlyList<SkillInfo> skills,
        IReadOnlyList<string> mcpServers,
        IReadOnlyList<CommandInfo>? commands,
        IReadOnlyList<string>? tools,
        PromptSources sources,
        bool mcpDeferred)
    {
        var toolNames = NormalizeTools(tools);
        var skillItems = new List<object?>(skills?.Count ?? 0);
        if (skills is not null)
        {
            foreach (var skill in skills)
            {
                skillItems.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = skill.Name,
                    ["description"] = SanitizeLine(skill.Description),
                });
            }
        }

        var serverItems = new List<object?>(mcpServers?.Count ?? 0);
        if (mcpServers is not null)
        {
            foreach (var server in mcpServers)
            {
                if (!string.IsNullOrWhiteSpace(server))
                {
                    serverItems.Add(server);
                }
            }
        }

        var commandItems = new List<object?>(commands?.Count ?? 0);
        if (commands is not null)
        {
            foreach (var command in commands)
            {
                commandItems.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = command.Name,
                    ["description"] = SanitizeLine(command.Description),
                });
            }
        }

        var contextItems = new List<object?>(sources.ContextFiles.Count);
        foreach (var file in sources.ContextFiles)
        {
            contextItems.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["path"] = file.Path,
                ["content"] = file.Content,
            });
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["os"] = RuntimeInformation.OSDescription,
            ["cwd"] = cwd,
            ["shellKind"] = shellKind,
            ["shellSyntax"] = shellSyntax,
            ["tools"] = toolNames.Select(name => (object?)name).ToList(),
            ["hasMcpSearch"] = toolNames.Contains("mcp_search", StringComparer.Ordinal),
            ["mcpDeferred"] = mcpDeferred,
            ["skills"] = skillItems,
            ["mcpServers"] = serverItems,
            ["commands"] = commandItems,
            ["internalUrls"] = InternalUrls.Select(url => (object?)url).ToList(),
            ["contextFiles"] = contextItems,
            ["appendPrompt"] = sources.AppendPrompt ?? string.Empty,
        };
    }

    private static List<string> NormalizeTools(IReadOnlyList<string>? tools)
    {
        if (tools is null)
        {
            return [.. DefaultTools];
        }

        var result = new List<string>(tools.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (!string.IsNullOrWhiteSpace(tool) && seen.Add(tool))
            {
                result.Add(tool);
            }
        }

        return result;
    }

    private static string? ResolveAgentSystem(WaitConfig config)
    {
        var agentName = string.IsNullOrWhiteSpace(config.DefaultAgent) ? "build" : config.DefaultAgent.Trim();
        AgentConfig? agent = null;
        if (config.Agents is not null && !config.Agents.TryGetValue(agentName, out agent))
        {
            foreach (var (key, value) in config.Agents)
            {
                if (key.Equals(agentName, StringComparison.OrdinalIgnoreCase))
                {
                    agent = value;
                    break;
                }
            }
        }

        if (agent is { IsAvailable: true } && !string.IsNullOrWhiteSpace(agent.System))
        {
            return agent.System.Trim();
        }

        return null;
    }

    private static string ShellSyntax(string kind) => kind.ToLowerInvariant() switch
    {
        "git-bash" or "bash" or "sh" or "zsh" or "posix" => "POSIX shell syntax",
        "cmd" or "cmd.exe" => "cmd.exe syntax",
        "powershell" or "pwsh" => "PowerShell syntax",
        _ => "the syntax of the configured shell",
    };

    private static string SanitizeLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
    }
}
