namespace Wait.Cli.Runtime;

public sealed partial class WaitRuntimeHost
{
    public ConfigInspectResponseDto InspectConfig(string? cwd = null) => _inspector.InspectConfig(cwd);

    public ConfigValidateResponseDto ValidateConfig(string? cwd = null, bool strict = false) =>
        _inspector.ValidateConfig(cwd, strict);

    public PermissionTestResponseDto TestPermission(PermissionTestRequestDto request) =>
        _inspector.TestPermission(request);

    public ApprovalsListResponseDto ListApprovals(string? workspace = null) =>
        _inspector.ListApprovals(workspace);

    public ApprovalsDeleteResponseDto DeleteApprovals(ApprovalsDeleteRequestDto request) =>
        _inspector.DeleteApprovals(request);

    public Task<McpInspectResponseDto> InspectMcpAsync(string? cwd = null, bool connect = false, CancellationToken ct = default) =>
        _inspector.InspectMcpAsync(cwd, connect, ct);

    public SkillsInspectResponseDto InspectSkills(string? cwd = null) => _inspector.InspectSkills(cwd);

    public CommandsInspectResponseDto InspectCommands(string? cwd = null) => _inspector.InspectCommands(cwd);

    public ToolsInspectResponseDto InspectTools(string? cwd = null) => _inspector.InspectTools(cwd);

    public PromptInspectResponseDto InspectPrompt(string? cwd = null) => _inspector.InspectPrompt(cwd);
}
