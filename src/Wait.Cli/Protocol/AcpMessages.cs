using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wait.Cli.Protocol;

public sealed record JsonRpcErrorObject(
    int Code,
    string Message,
    JsonElement? Data = null);

public sealed record JsonRpcRequestEnvelope(
    string Jsonrpc,
    JsonElement Id,
    string Method,
    JsonElement? Params = null);

public sealed record JsonRpcNotificationEnvelope(
    string Jsonrpc,
    string Method,
    JsonElement? Params = null);

public sealed record JsonRpcResponseEnvelope(
    string Jsonrpc,
    JsonElement Id,
    JsonElement? Result = null,
    JsonRpcErrorObject? Error = null);

public sealed record AcpAgentInfo(
    string Name,
    string Version);

public sealed record AcpMcpCapabilities(
    bool Http = true,
    bool Sse = false);

public sealed record AcpPromptCapabilities(
    bool Image = false);

public sealed record AcpSessionCapability;

public sealed record AcpSessionCapabilities(
    AcpSessionCapability? Delete = null,
    AcpSessionCapability? Close = null);

public sealed record AcpAgentCapabilities(
    bool LoadSession = false,
    AcpMcpCapabilities? McpCapabilities = null,
    AcpPromptCapabilities? PromptCapabilities = null,
    AcpSessionCapabilities? SessionCapabilities = null);

public sealed record InitializeParams(
    int ProtocolVersion,
    JsonElement? ClientCapabilities = null,
    JsonElement? ClientInfo = null);

public sealed record InitializeResponse(
    int ProtocolVersion,
    AcpAgentInfo AgentInfo,
    AcpAgentCapabilities AgentCapabilities);

public sealed record AcpMcpServer(
    string Name,
    string? Type = null,
    string? Url = null,
    string? Command = null,
    List<string>? Args = null,
    Dictionary<string, string>? Env = null,
    Dictionary<string, string>? Headers = null);

public sealed record AcpModelInfo(
    string ModelId,
    string Name,
    string? Description = null);

public sealed record AcpModelsState(
    List<AcpModelInfo> AvailableModels,
    string CurrentModelId);

public sealed record AcpModeInfo(
    string Id,
    string Name,
    string? Description = null);

public sealed record AcpModesState(
    string CurrentModeId,
    List<AcpModeInfo> AvailableModes);

public sealed record SessionNewParams(
    string Cwd,
    List<AcpMcpServer>? McpServers = null);

public sealed record SessionNewResponse(
    string SessionId,
    AcpModelsState? Models = null,
    AcpModesState? Modes = null,
    List<AcpConfigOption>? ConfigOptions = null);

public sealed record AcpConfigOptionChoice(
    string Value,
    string Name,
    string? Description = null);

public sealed record AcpConfigOption(
    string Id,
    string Name,
    string? Description,
    string? Category,
    string Type,
    string CurrentValue,
    List<AcpConfigOptionChoice> Options);

public sealed record SessionSetConfigOptionParams(
    string SessionId,
    string ConfigId,
    JsonElement Value);

public sealed record SessionSetConfigOptionResponse(
    List<AcpConfigOption> ConfigOptions);

public sealed record AcpContentBlock(
    string Type,
    string? Text = null,
    string? MimeType = null,
    string? Data = null);

public sealed record SessionPromptParams(
    string SessionId,
    List<AcpContentBlock> Prompt);

public sealed record SessionPromptResponse(
    string StopReason);

public sealed record SessionCancelParams(
    string SessionId);

public sealed record SessionLoadParams(
    string SessionId,
    string? Cwd = null,
    List<AcpMcpServer>? McpServers = null);

public sealed record SessionSetModelParams(
    string SessionId,
    string ModelId);

public sealed record SessionSetModelResponse(
    string? ModelId = null);

public sealed record SessionSetModeParams(
    string SessionId,
    string ModeId);

public sealed record SessionSetModeResponse;

public sealed record SessionDeleteParams(
    string SessionId);

public sealed record SessionDeleteResponse;

public sealed record SessionCloseParams(
    string SessionId);

public sealed record SessionCloseResponse;

public sealed record AcpToolLocation(
    string Path,
    int? Line = null);

public sealed record AcpToolContentItem(
    string Type,
    AcpContentBlock? Content = null,
    string? Path = null,
    string? OldText = null,
    string? NewText = null);

public sealed record AcpCommandInput(
    string Hint);

public sealed record AcpCommandMeta(
    string Scope,
    string Path);

public sealed record AcpCommandInfo(
    string Name,
    string Description,
    AcpCommandInput? Input = null,
    [property: JsonPropertyName("_meta")] AcpCommandMeta? Meta = null);

public sealed record AcpCompactionSummaryEntry(
    string Type,
    string Text);

public sealed record AcpSessionUpdate(
    string SessionUpdate,
    AcpContentBlock? Content = null,
    string? Title = null,
    string? Status = null,
    long? Used = null,
    long? Size = null,
    string? CurrentModeId = null,
    string? UpdatedAt = null,
    List<AcpCommandInfo>? AvailableCommands = null,
    string? CompactionId = null,
    string? Error = null,
    List<AcpCompactionSummaryEntry>? Summary = null,
    List<AcpConfigOption>? ConfigOptions = null);

public sealed record AcpToolCallUpdate(
    string SessionUpdate,
    string? ToolCallId = null,
    string? Title = null,
    string? Kind = null,
    string? Status = null,
    JsonElement? RawInput = null,
    JsonElement? RawOutput = null,
    List<AcpToolContentItem>? Content = null,
    List<AcpToolLocation>? Locations = null);

public sealed record SessionUpdateNotification(
    string SessionId,
    AcpSessionUpdate Update);

public sealed record ToolSessionUpdateNotification(
    string SessionId,
    AcpToolCallUpdate Update);

public sealed record AcpPermissionOption(
    string OptionId,
    string Name,
    string Kind);

public sealed record AcpPermissionToolCall(
    string ToolCallId,
    string? Title = null,
    string? Kind = null,
    string? Status = null,
    JsonElement? RawInput = null,
    List<AcpToolContentItem>? Content = null,
    List<AcpToolLocation>? Locations = null);

public sealed record RequestPermissionParams(
    string SessionId,
    AcpPermissionToolCall ToolCall,
    List<AcpPermissionOption> Options);

public sealed record AcpPermissionOutcome(
    string Outcome,
    string? OptionId = null);

public sealed record RequestPermissionResponse(
    AcpPermissionOutcome Outcome);

public sealed record SessionBusyErrorData(
    string Reason);

public sealed record DetailsErrorData(
    string Details);
