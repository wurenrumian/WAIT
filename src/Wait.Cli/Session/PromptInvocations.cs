using System.Text;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;

namespace Wait.Cli.Session;

/// <summary>Expanded prompt text, or a user-facing error that must not reach the model.</summary>
internal sealed record PromptInvocation(string? Text, string? Error);

/// <summary>
/// Expands <c>/skill:&lt;name&gt;</c> and custom <c>/&lt;command&gt;</c> invocations into the prompt
/// sent to the model (and stored in the session log so replays keep the instructions).
/// </summary>
internal static class PromptInvocations
{
    public static PromptInvocation? TryExpand(
        string promptText,
        IReadOnlyList<SkillInfo> skills,
        IReadOnlyList<CommandInfo> commands)
    {
        if (string.IsNullOrEmpty(promptText) || promptText[0] != '/')
        {
            return null;
        }

        var newline = promptText.IndexOf('\n');
        var firstLine = (newline < 0 ? promptText : promptText[..newline]).TrimEnd('\r');
        var separator = firstLine.IndexOfAny([' ', '\t']);
        var token = separator < 0 ? firstLine : firstLine[..separator];
        var firstRest = separator < 0 ? string.Empty : firstLine[(separator + 1)..].TrimStart();
        var rest = newline < 0
            ? firstRest
            : (firstRest.Length == 0 ? string.Empty : firstRest + "\n") + promptText[(newline + 1)..];
        var args = rest.Trim();

        if (token.StartsWith("/skill:", StringComparison.OrdinalIgnoreCase))
        {
            return ExpandSkill(token[7..], args, skills);
        }

        if (token.Length <= 1)
        {
            return null;
        }

        var commandName = token[1..];
        var command = commands.FirstOrDefault(c => c.Name.Equals(commandName, StringComparison.OrdinalIgnoreCase));
        if (command is null)
        {
            return null;
        }

        var template = CommandLoader.ReadTemplate(command);
        if (string.IsNullOrWhiteSpace(template))
        {
            return new PromptInvocation(null, $"Command '/{commandName}' has no readable template.");
        }

        var expanded = template.Contains("$ARGUMENTS", StringComparison.Ordinal)
            ? template.Replace("$ARGUMENTS", args, StringComparison.Ordinal)
            : args.Length > 0 ? template.TrimEnd() + "\n\n" + args : template;
        return new PromptInvocation(expanded.Trim(), null);
    }

    private static PromptInvocation ExpandSkill(
        string name,
        string args,
        IReadOnlyList<SkillInfo> skills)
    {
        if (name.Length == 0)
        {
            return new PromptInvocation(null, "Usage: /skill:<name> [arguments]");
        }

        var skill = skills.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (skill is null)
        {
            return new PromptInvocation(null, $"Unknown skill: {name}");
        }

        var body = SkillLoader.ReadSkillBody(skill);
        if (string.IsNullOrWhiteSpace(body))
        {
            return new PromptInvocation(null, $"Skill '{skill.Name}' has no readable {SkillLoader.SkillFileName}.");
        }

        var builder = new StringBuilder();
        builder.Append("[IMPORTANT: User invoked the \"").Append(skill.Name)
            .Append("\" skill; follow its instructions. Full skill below:]\n\n");
        builder.Append(body.TrimEnd());
        builder.Append("\n\n[Skill directory: ").Append(skill.Directory).Append("]\n");
        builder.Append("Resolve relative paths in this skill (scripts/, references/, assets/...) against this absolute directory before reading or running them.");
        if (args.Length > 0)
        {
            builder.Append("\n\nUser: ").Append(args);
        }

        return new PromptInvocation(builder.ToString(), null);
    }
}
