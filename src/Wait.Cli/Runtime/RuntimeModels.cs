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
internal partial class RuntimeJsonContext : JsonSerializerContext;
