using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Wait.Cli.Tools.Mcp;

/// <summary>
/// Shared MCP JSON-RPC frame codec: request/notification encoding and response/error decoding
/// used by both the stdio and HTTP transports so their wire behavior cannot drift.
/// </summary>
internal static class McpJson
{
    public static readonly JsonElement Null = Parse("null");

    public static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Builds a JSON object from property-writing callbacks and returns the owning document (no
    /// intermediate clone). Callers dispose the document once the request has consumed the element.
    /// </summary>
    public static JsonDocument WriteDocument(Action<Utf8JsonWriter> writeProperties)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(buffer.WrittenMemory);
    }

    /// <summary>Encodes a JSON-RPC request (with id) or notification (without id) frame.</summary>
    public static ArrayBufferWriter<byte> BuildRequest(long? id, string method, JsonElement? parameters)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            if (id.HasValue)
            {
                writer.WriteNumber("id", id.Value);
            }

            writer.WriteString("method", method);
            if (parameters.HasValue)
            {
                writer.WritePropertyName("params");
                parameters.Value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return buffer;
    }

    /// <summary>Encodes the JSON-RPC method-not-found error response for a server-initiated request.</summary>
    public static ArrayBufferWriter<byte> BuildMethodNotFoundResponse(JsonElement id)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            id.WriteTo(writer);
            writer.WritePropertyName("error");
            writer.WriteStartObject();
            writer.WriteNumber("code", -32601);
            writer.WriteString("message", "Method not found");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer;
    }

    /// <summary>Reads a JSON-RPC error object from a response envelope when present.</summary>
    public static bool TryReadProtocolError(JsonElement root, out McpProtocolException error)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("error", out var errorElement) &&
            errorElement.ValueKind == JsonValueKind.Object)
        {
            var code = errorElement.TryGetProperty("code", out var codeElement) && codeElement.TryGetInt32(out var parsedCode)
                ? parsedCode
                : -32603;
            var message = errorElement.TryGetProperty("message", out var messageElement) &&
                          messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString() ?? "MCP error"
                : "MCP error";
            JsonElement? data = errorElement.TryGetProperty("data", out var dataElement)
                ? dataElement.Clone()
                : null;
            error = new McpProtocolException(code, message, data);
            return true;
        }

        error = null!;
        return false;
    }

    /// <summary>Whitespace-minified JSON schema used by compact MCP tool discovery output.</summary>
    public static string CompactSchema(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "{}";
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var buffer = new ArrayBufferWriter<byte>(256);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                doc.RootElement.WriteTo(writer);
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (JsonException)
        {
            return CollapseWhitespace(json);
        }
    }

    private static string CollapseWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        var inWhitespace = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                inWhitespace = true;
                continue;
            }

            if (inWhitespace && sb.Length > 0)
            {
                sb.Append(' ');
            }

            inWhitespace = false;
            sb.Append(c);
        }

        return sb.ToString();
    }
}
