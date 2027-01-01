using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wait.Cli.Protocol;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(JsonRpcRequestEnvelope))]
[JsonSerializable(typeof(JsonRpcNotificationEnvelope))]
[JsonSerializable(typeof(JsonRpcResponseEnvelope))]
[JsonSerializable(typeof(JsonRpcErrorObject))]
[JsonSerializable(typeof(InitializeParams))]
[JsonSerializable(typeof(InitializeResponse))]
[JsonSerializable(typeof(SessionNewParams))]
[JsonSerializable(typeof(SessionNewResponse))]
[JsonSerializable(typeof(SessionPromptParams))]
[JsonSerializable(typeof(SessionPromptResponse))]
[JsonSerializable(typeof(SessionCancelParams))]
[JsonSerializable(typeof(SessionLoadParams))]
[JsonSerializable(typeof(SessionSetModelParams))]
[JsonSerializable(typeof(SessionSetModelResponse))]
[JsonSerializable(typeof(SessionSetModeParams))]
[JsonSerializable(typeof(SessionSetModeResponse))]
[JsonSerializable(typeof(SessionSetConfigOptionParams))]
[JsonSerializable(typeof(SessionSetConfigOptionResponse))]
[JsonSerializable(typeof(SessionDeleteParams))]
[JsonSerializable(typeof(SessionDeleteResponse))]
[JsonSerializable(typeof(SessionCloseParams))]
[JsonSerializable(typeof(SessionCloseResponse))]
[JsonSerializable(typeof(AcpConfigOption))]
[JsonSerializable(typeof(AcpConfigOptionChoice))]
[JsonSerializable(typeof(AcpModeInfo))]
[JsonSerializable(typeof(AcpModesState))]
[JsonSerializable(typeof(AcpModelsState))]
[JsonSerializable(typeof(AcpModelInfo))]
[JsonSerializable(typeof(SessionUpdateNotification))]
[JsonSerializable(typeof(AcpSessionUpdate))]
[JsonSerializable(typeof(ToolSessionUpdateNotification))]
[JsonSerializable(typeof(AcpToolCallUpdate))]
[JsonSerializable(typeof(AcpToolContentItem))]
[JsonSerializable(typeof(AcpToolLocation))]
[JsonSerializable(typeof(AcpCommandInfo))]
[JsonSerializable(typeof(AcpCommandInput))]
[JsonSerializable(typeof(AcpCommandMeta))]
[JsonSerializable(typeof(AcpCompactionSummaryEntry))]
[JsonSerializable(typeof(RequestPermissionParams))]
[JsonSerializable(typeof(RequestPermissionResponse))]
[JsonSerializable(typeof(SessionBusyErrorData))]
[JsonSerializable(typeof(DetailsErrorData))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class AcpJsonContext : JsonSerializerContext
{
    public static JsonElement ToElement<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        return JsonSerializer.SerializeToElement(value, typeInfo);
    }
}
