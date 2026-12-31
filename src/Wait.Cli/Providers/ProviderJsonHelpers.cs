using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Wait.Cli.Providers;

/// <summary>JSON/SSE payload helpers shared by the provider request writers and stream readers.</summary>
internal static class ProviderJsonHelpers
{
    public static JsonDocument ParseSseJson(ReadOnlyMemory<byte> dataUtf8, string providerLabel)
    {
        try
        {
            return JsonDocument.Parse(dataUtf8);
        }
        catch (JsonException ex)
        {
            throw new ProviderRequestException($"Invalid JSON in {providerLabel} stream: {ex.Message}", inner: ex);
        }
    }

    /// <summary>UTF-8 byte equivalent of <see cref="string.IsNullOrWhiteSpace(string)"/> for SSE payloads.</summary>
    public static bool IsNullOrWhiteSpaceUtf8(ReadOnlyMemory<byte> dataUtf8)
    {
        var span = dataUtf8.Span;
        if (span.Length == 0)
        {
            return true;
        }

        foreach (var b in span)
        {
            if (b > 0x7F)
            {
                return string.IsNullOrWhiteSpace(Encoding.UTF8.GetString(span));
            }

            if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n' && b != 0x0B && b != 0x0C)
            {
                return false;
            }
        }

        return true;
    }

    public static string? TryGetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public static long? TryGetLong(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out var l))
            {
                return l;
            }

            if (value.TryGetDouble(out var d))
            {
                return (long)d;
            }
        }

        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static int? TryGetInt(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i))
        {
            return i;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static bool TryGetBool(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.True;

    public static string? JoinText(IReadOnlyList<ContentPart> parts, string separator = "\n")
    {
        string? single = null;
        StringBuilder? builder = null;
        foreach (var part in parts)
        {
            if (part is not TextPart text)
            {
                continue;
            }

            if (builder is null)
            {
                if (single is null)
                {
                    single = text.Text;
                    continue;
                }

                builder = new StringBuilder(single);
            }

            builder.Append(separator).Append(text.Text);
        }

        return builder?.ToString() ?? single;
    }

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes <c>"propertyName":"data:&lt;mime&gt;;base64,&lt;base64&gt;"</c> by encoding the data URL
    /// straight into a pooled UTF-8 buffer, avoiding megabyte UTF-16 base64 strings.
    /// </summary>
    public static void WriteDataUrlProperty(Utf8JsonWriter writer, string propertyName, ImagePart image)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(image);
        writer.WritePropertyName(propertyName);

        var mime = image.MimeType ?? string.Empty;
        var data = image.Data;
        var prefixCapacity = 5 + Utf8NoBom.GetMaxByteCount(mime.Length) + 8;
        var base64Length = ((data.Length + 2) / 3) * 4;
        var rented = ArrayPool<byte>.Shared.Rent(prefixCapacity + base64Length);
        try
        {
            var span = rented.AsSpan();
            "data:"u8.CopyTo(span);
            var written = 5;
            written += Utf8NoBom.GetBytes(mime, span[written..]);
            ";base64,"u8.CopyTo(span[written..]);
            written += 8;
            Base64.EncodeToUtf8(data, span[written..], out _, out var base64Written);
            writer.WriteStringValue(span[..(written + base64Written)]);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static bool TryWriteJsonObject(Utf8JsonWriter writer, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            document.RootElement.WriteTo(writer);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static readonly ConditionalWeakTable<string, CachedSchema> SchemaCache = new();

    private sealed class CachedSchema(byte[]? utf8)
    {
        public byte[]? Utf8 { get; } = utf8;
    }

    /// <summary>Writes a JSON schema object, falling back to <c>{"type":"object","properties":{}}</c>.</summary>
    public static void WriteJsonSchema(Utf8JsonWriter writer, string? schema)
    {
        if (!string.IsNullOrWhiteSpace(schema))
        {
            if (!SchemaCache.TryGetValue(schema, out var cached))
            {
                cached = SchemaCache.GetValue(schema, static s => new CachedSchema(ValidateSchemaUtf8(s)));
            }

            if (cached.Utf8 is { } utf8)
            {
                writer.WriteRawValue(utf8, skipInputValidation: true);
                return;
            }
        }

        writer.WriteStartObject();
        writer.WriteString("type", "object");
        writer.WriteStartObject("properties");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static byte[]? ValidateSchemaUtf8(string schema)
    {
        try
        {
            using var document = JsonDocument.Parse(schema);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return Encoding.UTF8.GetBytes(schema);
    }

    /// <summary>Writes tool-call arguments as an object, falling back to <c>{"_raw": args}</c>.</summary>
    public static void WriteToolInputObject(Utf8JsonWriter writer, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }

        if (TryWriteJsonObject(writer, argumentsJson))
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("_raw", argumentsJson);
        writer.WriteEndObject();
    }
}
