using System.Text.Json.Serialization;

namespace Wait.Cli.Runtime;

/// <summary>Protocol-independent permission policy for non-ACP hosts (<c>w8 serve</c> / <c>w8 run</c>).</summary>
public enum RuntimePermissionMode
{
    /// <summary>Publish pending permission requests to the event receiver plane and await an explicit decision.</summary>
    Interactive,

    /// <summary>Auto-approve ask-level prompts with allow_once (hard-deny permissions/policies still deny).</summary>
    AllowAll,

    /// <summary>Auto-reject ask-level prompts with reject_once so non-interactive scripts never hang.</summary>
    DenyAsk,
}

public sealed record PromptImageInput(string MimeType, string DataBase64);

public sealed record OpenSessionOptions(
    string? Cwd = null,
    string? Model = null,
    string? Mode = null,
    string? Effort = null);

public sealed record LoadSessionOptions(
    string SessionId,
    string? Cwd = null);

public sealed class RuntimeControlException : Exception
{
    public int StatusCode { get; }

    public string Code { get; }

    public RuntimeControlException(int statusCode, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>
/// Standalone, ACP-free event emitted by <see cref="WaitRuntimeHost"/> onto the receiver plane
/// (<see cref="RuntimeEventHub"/>, SSE streams, and <c>w8 run --format jsonl</c>).
/// </summary>
public sealed class RuntimeEvent
{
    public long Seq { get; set; }
    public string Timestamp { get; init; } = DateTimeOffset.UtcNow.ToString("O");
    public string SessionId { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string? Text { get; init; }
    public string? ToolCallId { get; init; }
    public string? Title { get; init; }
    public string? Kind { get; init; }
    public string? Status { get; init; }
    public string? StopReason { get; init; }
    public string? Mode { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public IReadOnlyList<string>? Efforts { get; init; }
    public long? UsedTokens { get; init; }
    public long? ContextWindow { get; init; }
    public string? CompactionId { get; init; }
    public string? Summary { get; init; }
    public string? RequestId { get; init; }
    public string? Decision { get; init; }
    public IReadOnlyList<string>? Options { get; init; }
    public IReadOnlyList<string>? Locations { get; init; }
    public string? Error { get; init; }

    // Foreground tool progress (tool_call_update with status in_progress; never persisted).
    public string? Stage { get; init; }
    public string? Reason { get; init; }
    public long? ElapsedMs { get; init; }
    public int? Lines { get; init; }
    public long? Bytes { get; init; }
    public string? Preview { get; init; }

    // Subagent run lifecycle (run_started / run_progress / run_finished).
    public string? RunId { get; init; }
    public string? BatchId { get; init; }
    public string? TurnId { get; init; }
    public string? Agent { get; init; }
    public long? Revision { get; init; }
    public string? Name { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
}

public sealed class PendingPermissionDto
{
    public string RequestId { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string ToolCallId { get; init; } = string.Empty;
    public string? Title { get; init; }
    public string? Kind { get; init; }
    public string? Summary { get; init; }
    public IReadOnlyList<string> Options { get; init; } = [];
    public string CreatedAt { get; init; } = DateTimeOffset.UtcNow.ToString("O");
}

public sealed class SessionSnapshotDto
{
    public string SessionId { get; init; } = string.Empty;
    public string Cwd { get; init; } = string.Empty;
    public string? Title { get; init; }
    public string? Model { get; init; }
    public string Mode { get; init; } = string.Empty;
    public string? Effort { get; init; }
    public IReadOnlyList<string> AvailableEfforts { get; init; } = [];
    public bool Busy { get; init; }
    public long? UsedTokens { get; init; }
    public long? ContextWindow { get; init; }
    public IReadOnlyList<PendingPermissionDto> PendingPermissions { get; init; } = [];
}

public sealed class SessionListDto
{
    public IReadOnlyList<SessionSnapshotDto> Sessions { get; init; } = [];
}

public sealed class RuntimeModelDto
{
    public string Id { get; init; } = string.Empty;
    public string Provider { get; init; } = string.Empty;
    public string Api { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public long ContextWindow { get; init; }
    public long MaxOutput { get; init; }
    public bool? Vision { get; init; }
    public bool Reasoning { get; init; }
    public bool ToolCall { get; init; }
    public IReadOnlyList<string> Efforts { get; init; } = [];
}

public sealed class RuntimeModelsResponseDto
{
    public string? DefaultModelId { get; init; }
    public IReadOnlyList<RuntimeModelDto> Models { get; init; } = [];
}

public sealed class HealthResponseDto
{
    public string Status { get; init; } = "ok";
    public string Version { get; init; } = string.Empty;
    public int ActiveSessions { get; init; }
    public int PendingPermissions { get; init; }
    public int EventSubscribers { get; init; }
}

public sealed class ErrorResponseDto
{
    public string Code { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
}

public sealed class OpenSessionRequestDto
{
    public string? Cwd { get; set; }
    public string? Model { get; set; }
    public string? Mode { get; set; }
    public string? Effort { get; set; }
}

public sealed class LoadSessionRequestDto
{
    public string? Cwd { get; set; }
}

public sealed class PromptRequestDto
{
    public string? Prompt { get; set; }
    public List<PromptImageInput>? Images { get; set; }
}

public sealed class PromptResponseDto
{
    public string SessionId { get; init; } = string.Empty;
    public string StopReason { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public string? Model { get; init; }
    public long? UsedTokens { get; init; }
    public long? ContextWindow { get; init; }
    public int ToolCalls { get; init; }
}

public sealed class SetModeRequestDto
{
    public string? Mode { get; set; }
}

public sealed class SetModelRequestDto
{
    public string? Model { get; set; }
}

public sealed class SetEffortRequestDto
{
    public string? Effort { get; set; }
}

public sealed class PermissionDecisionRequestDto
{
    public string? Decision { get; set; }
}

public sealed class ActionResultDto
{
    public bool Ok { get; init; }
    public string? Message { get; init; }
}

public sealed class ConfigSourceDto
{
    public string Layer { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
}

public sealed class ConfigInspectResponseDto
{
    public string Cwd { get; init; } = string.Empty;
    public bool UntrustedProject { get; init; }
    public IReadOnlyList<ConfigSourceDto> Sources { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public string? DefaultModelId { get; init; }
    public int ModelCount { get; init; }
    public int ProviderCount { get; init; }
    public int McpServerCount { get; init; }
    public string ShellKind { get; init; } = string.Empty;
    public string ShellPath { get; init; } = string.Empty;
}

public sealed class ConfigValidateRequestDto
{
    public string? Cwd { get; set; }
    public bool Strict { get; set; }
}

public sealed class ConfigValidateResponseDto
{
    public bool Ok { get; init; }
    public bool Strict { get; init; }
    public string Cwd { get; init; } = string.Empty;
    public IReadOnlyList<ConfigSourceDto> Sources { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public sealed class PermissionTestRequestDto
{
    public string? Action { get; set; }
    public string? Resource { get; set; }
    public string? Cwd { get; set; }
    public string? Mode { get; set; }
    public string? ToolName { get; set; }
}

public sealed class PermissionTestResponseDto
{
    public string Action { get; init; } = string.Empty;
    public string Resource { get; init; } = string.Empty;
    public string CanonicalPath { get; init; } = string.Empty;
    public string Mode { get; init; } = string.Empty;
    public string? ExternalDirectoryEffect { get; init; }
    public string PermissionEffect { get; init; } = string.Empty;
    public bool ForceAsk { get; init; }
    public bool PersistedAllowed { get; init; }
    public string FinalEffect { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
}

public sealed class ApprovalEntryDto
{
    public string Workspace { get; init; } = string.Empty;
    public string Action { get; init; } = string.Empty;
    public string Tool { get; init; } = string.Empty;
}

public sealed class ApprovalsListResponseDto
{
    public string Path { get; init; } = string.Empty;
    public IReadOnlyList<ApprovalEntryDto> Entries { get; init; } = [];
}

public sealed class ApprovalsDeleteRequestDto
{
    public string? Workspace { get; set; }
    public string? Action { get; set; }
    public string? Tool { get; set; }
    public bool All { get; set; }
}

public sealed class ApprovalsDeleteResponseDto
{
    public int Removed { get; init; }
    public int Remaining { get; init; }
}

public sealed class McpServerInspectDto
{
    public string Name { get; init; } = string.Empty;
    public string Transport { get; init; } = string.Empty;
    public string? Url { get; init; }
    public IReadOnlyList<string>? Command { get; init; }
    public bool? Connected { get; init; }
    public bool? Deferred { get; init; }
    public int? ToolCount { get; init; }
    public IReadOnlyList<string>? Tools { get; init; }
    public long? ElapsedMs { get; init; }
    public string? Error { get; init; }
}

public sealed class McpInspectResponseDto
{
    public string Cwd { get; init; } = string.Empty;
    public bool Connected { get; init; }
    public IReadOnlyList<McpServerInspectDto> Servers { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed class SkillInspectDto
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Directory { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
}

public sealed class SkillsInspectResponseDto
{
    public string Cwd { get; init; } = string.Empty;
    public IReadOnlyList<SkillInspectDto> Skills { get; init; } = [];
}

public sealed class CommandInspectDto
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public bool HasInlineTemplate { get; init; }
    public string? Agent { get; init; }
    public string? Model { get; init; }
}

public sealed class CommandsInspectResponseDto
{
    public string Cwd { get; init; } = string.Empty;
    public IReadOnlyList<CommandInspectDto> Commands { get; init; } = [];
}

public sealed class ToolInspectDto
{
    public string Name { get; init; } = string.Empty;
    public string PermissionAction { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
}

public sealed class ToolsInspectResponseDto
{
    public string Cwd { get; init; } = string.Empty;
    public IReadOnlyList<ToolInspectDto> Tools { get; init; } = [];
}

public sealed class PromptInspectResponseDto
{
    public string Cwd { get; init; } = string.Empty;
    public bool UntrustedProject { get; init; }
    public long EstimatedTokens { get; init; }
    public IReadOnlyList<string> ContextFiles { get; init; } = [];
    public bool HasCustomSystemPrompt { get; init; }
    public bool HasAppendPrompt { get; init; }
    public string SystemPrompt { get; init; } = string.Empty;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RuntimeEvent))]
[JsonSerializable(typeof(PendingPermissionDto))]
[JsonSerializable(typeof(SessionSnapshotDto))]
[JsonSerializable(typeof(SessionListDto))]
[JsonSerializable(typeof(RuntimeModelDto))]
[JsonSerializable(typeof(RuntimeModelsResponseDto))]
[JsonSerializable(typeof(HealthResponseDto))]
[JsonSerializable(typeof(ErrorResponseDto))]
[JsonSerializable(typeof(OpenSessionRequestDto))]
[JsonSerializable(typeof(LoadSessionRequestDto))]
[JsonSerializable(typeof(PromptRequestDto))]
[JsonSerializable(typeof(PromptResponseDto))]
[JsonSerializable(typeof(SetModeRequestDto))]
[JsonSerializable(typeof(SetModelRequestDto))]
[JsonSerializable(typeof(SetEffortRequestDto))]
[JsonSerializable(typeof(PermissionDecisionRequestDto))]
[JsonSerializable(typeof(ActionResultDto))]
[JsonSerializable(typeof(ConfigSourceDto))]
[JsonSerializable(typeof(ConfigInspectResponseDto))]
[JsonSerializable(typeof(ConfigValidateRequestDto))]
[JsonSerializable(typeof(ConfigValidateResponseDto))]
[JsonSerializable(typeof(PermissionTestRequestDto))]
[JsonSerializable(typeof(PermissionTestResponseDto))]
[JsonSerializable(typeof(ApprovalEntryDto))]
[JsonSerializable(typeof(ApprovalsListResponseDto))]
[JsonSerializable(typeof(ApprovalsDeleteRequestDto))]
[JsonSerializable(typeof(ApprovalsDeleteResponseDto))]
[JsonSerializable(typeof(McpServerInspectDto))]
[JsonSerializable(typeof(McpInspectResponseDto))]
[JsonSerializable(typeof(SkillInspectDto))]
[JsonSerializable(typeof(SkillsInspectResponseDto))]
[JsonSerializable(typeof(CommandInspectDto))]
[JsonSerializable(typeof(CommandsInspectResponseDto))]
[JsonSerializable(typeof(ToolInspectDto))]
[JsonSerializable(typeof(ToolsInspectResponseDto))]
[JsonSerializable(typeof(PromptInspectResponseDto))]
internal partial class RuntimeJsonContext : JsonSerializerContext;
