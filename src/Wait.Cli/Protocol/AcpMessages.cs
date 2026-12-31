using System.Text.Json;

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

public sealed record AcpAgentCapabilities(
    bool LoadSession = false,
    AcpMcpCapabilities? McpCapabilities = null);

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
    AcpModesState? Modes = null);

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

public sealed record AcpToolLocation(
    string Path,
    int? Line = null);

public sealed record AcpToolContentItem(
    string Type,
    AcpContentBlock? Content = null,
    string? Path = null,
    string? OldText = null,
    string? NewText = null);

public sealed record AcpCommandInfo(
    string Name,
    string Description);

public sealed record AcpCompactionSummaryEntry(
    string Type,
    string Text);

public sealed record AcpSessionUpdate(
    string SessionUpdate,
    AcpContentBlock? Content = null,
    string? ToolCallId = null,
    string? Title = null,
    string? Kind = null,
    string? Status = null,
    JsonElement?     RawInput = null,
    JsonElement? RawOutput = null,
    List<AcpToolLocation>? Locations = null,
    long? Used = null,
    long? Size = null,
    string? CurrentModeId = null,
    string? UpdatedAt = null,
    List<AcpCommandInfo>? AvailableCommands = null,
    string? CompactionId = null,
    string? Error = null,
    List<AcpCompactionSummaryEntry>? Summary = null);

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

public sealed record ShellRawOutput(
    string Stdout,
    string Stderr,
    int ExitCode);

public sealed record TraceRecord(
    string Timestamp,
    string Direction,
    string Message);

public sealed record OmpMcpFile(
    Dictionary<string, OmpMcpEntry>? McpServers = null);

public sealed record OmpMcpEntry(
    string? Type = null,
    string? Url = null,
    string? Command = null,
    List<string>? Args = null,
    Dictionary<string, string>? Env = null,
    Dictionary<string, string>? Headers = null,
    bool? Disabled = null);
