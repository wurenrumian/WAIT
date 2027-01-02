using System.Text.Json;
using Wait.Cli.Providers;
using Wait.Cli.Tools;
using Wait.Cli.Transport;

namespace Wait.Cli.Tools.Mcp;

/// <summary>Raised when an MCP server returns a JSON-RPC error object.</summary>
public sealed class McpProtocolException : Exception
{
    public int Code { get; }
    public JsonElement? ErrorData { get; }

    public McpProtocolException(int code, string message, JsonElement? data = null)
        : base(message)
    {
        Code = code;
        ErrorData = data;
    }
}

/// <summary>Raised when the underlying MCP transport fails (pipe closed, HTTP error, bad payload).</summary>
public sealed class McpTransportException : Exception
{
    /// <summary>
    /// True when the request may have reached the server (write started, response awaited or
    /// unparseable). False only when the request provably never left the client.
    /// </summary>
    public bool RequestSent { get; }

    public McpTransportException(string message, bool requestSent = false)
        : base(message)
    {
        RequestSent = requestSent;
    }

    public McpTransportException(string message, Exception? inner, bool requestSent = false)
        : base(message, inner)
    {
        RequestSent = requestSent;
    }
}

/// <summary>
/// Minimal JSON-RPC 2.0 transport used by MCP clients. Implementations own request id
/// generation and response correlation; each call carries its own cancellation token
/// (McpConnection layers the per-request timeout on top).
/// </summary>
public interface IMcpTransport : IAsyncDisposable
{
    bool IsAlive { get; }

    Task<JsonElement> RequestAsync(string method, JsonElement? parameters, CancellationToken ct);

    Task NotifyAsync(string method, JsonElement? parameters, CancellationToken ct);
}

public sealed record McpToolDescriptor(string Name, string Description, string InputSchemaJson)
{
    public const string DefaultInputSchema = """{"type":"object","properties":{}}""";
}

/// <summary>
/// MCP JSON-RPC session over an <see cref="IMcpTransport"/>: initialize handshake,
/// paginated tools/list and tools/call with content mapping.
/// </summary>
public sealed class McpConnection : IAsyncDisposable
{
    /// <summary>Product version reported in MCP clientInfo (derived from the assembly, never hardcoded).</summary>
    public static readonly string ClientVersion = FormatAssemblyVersion(typeof(McpConnection).Assembly.GetName().Version);

    private static readonly JsonElement InitializeParameters = BuildInitializeParameters();

    private static string FormatAssemblyVersion(Version? version) =>
        version is null
            ? "1.0.0"
            : $"{version.Major}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}";

    private static JsonElement BuildInitializeParameters()
    {
        using var doc = McpJson.WriteDocument(writer =>
        {
            writer.WriteString("protocolVersion", "2025-03-26");
            writer.WriteStartObject("capabilities");
            writer.WriteEndObject();
            writer.WriteStartObject("clientInfo");
            writer.WriteString("name", "w8");
            writer.WriteString("version", ClientVersion);
            writer.WriteEndObject();
        });
        return doc.RootElement.Clone();
    }

    private readonly IMcpTransport _transport;
    private readonly int _timeoutMs;
    private readonly TraceLogger _trace;
    private int _disposed;

    public McpConnection(IMcpTransport transport, int timeoutMs, TraceLogger trace)
    {
        _transport = transport;
        _timeoutMs = timeoutMs > 0 ? timeoutMs : 30000;
        _trace = trace;
    }

    public bool IsAlive => Volatile.Read(ref _disposed) == 0 && _transport.IsAlive;

    /// <summary>Runs initialize + notifications/initialized (MCP 2025-03-26 handshake).</summary>
    public async Task InitializeAsync(CancellationToken ct)
    {
        var result = await RequestCoreAsync("initialize", InitializeParameters, ct).ConfigureAwait(false);
        _trace.Log("mcp", $"initialize ok: {Summarize(result)}");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeoutMs);
        try
        {
            await _transport.NotifyAsync("notifications/initialized", null, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("MCP initialize cancelled.", ct);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"MCP notification 'notifications/initialized' timed out after {_timeoutMs} ms.");
        }
    }

    /// <summary>
    /// Lists tools, following nextCursor pagination. Stops on empty/repeated cursor or after
    /// <paramref name="maxPages"/> pages to guard against runaway servers.
    /// </summary>
    public async Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken ct, int maxPages = 20, int timeoutMs = 0)
    {
        if (maxPages < 1)
        {
            maxPages = 1;
        }

        var tools = new List<McpToolDescriptor>();
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);

        for (var page = 0; page < maxPages; page++)
        {
            JsonElement? parameters = null;
            JsonDocument? cursorDocument = null;
            if (cursor is not null)
            {
                var c = cursor;
                cursorDocument = McpJson.WriteDocument(writer => writer.WriteString("cursor", c));
                parameters = cursorDocument.RootElement;
            }

            JsonElement result;
            try
            {
                result = await RequestCoreAsync("tools/list", parameters, ct, timeoutMs).ConfigureAwait(false);
            }
            finally
            {
                cursorDocument?.Dispose();
            }

            if (result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("tools", out var toolArray) &&
                toolArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in toolArray.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var name = GetString(item, "name");
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }

                    var description = GetString(item, "description") ?? string.Empty;
                    var schema = item.TryGetProperty("inputSchema", out var inputSchema) &&
                                 inputSchema.ValueKind == JsonValueKind.Object
                        ? inputSchema.GetRawText()
                        : McpToolDescriptor.DefaultInputSchema;
                    tools.Add(new McpToolDescriptor(name, description, schema));
                }
            }

            var next = result.ValueKind == JsonValueKind.Object ? GetString(result, "nextCursor") : null;
            if (string.IsNullOrEmpty(next))
            {
                break;
            }

            if (!seenCursors.Add(next))
            {
                break;
            }

            cursor = next;
        }

        return tools;
    }

    /// <summary>Calls a tool and maps MCP content items into a <see cref="ToolResult"/>.</summary>
    public async Task<ToolResult> CallToolAsync(string toolName, JsonElement arguments, CancellationToken ct)
    {
        using var parameters = McpJson.WriteDocument(writer =>
        {
            writer.WriteString("name", toolName);
            writer.WritePropertyName("arguments");
            if (arguments.ValueKind == JsonValueKind.Undefined)
            {
                writer.WriteStartObject();
                writer.WriteEndObject();
            }
            else
            {
                arguments.WriteTo(writer);
            }
        });

        var result = await RequestCoreAsync("tools/call", parameters.RootElement, ct).ConfigureAwait(false);
        return MapToolResult(result);
    }

    internal static ToolResult MapToolResult(JsonElement result)
    {
        const int MaxStructuredFallbackChars = 16 * 1024;

        var texts = new List<string>();
        var images = new List<ImagePart>();
        JsonElement? structured = null;
        var isError = false;

        if (result.ValueKind == JsonValueKind.Object)
        {
            if (result.TryGetProperty("isError", out var errorFlag) && errorFlag.ValueKind == JsonValueKind.True)
            {
                isError = true;
            }

            if (result.TryGetProperty("structuredContent", out var structuredProp)
                && structuredProp.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                structured = structuredProp.Clone();
            }

            if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in content.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var type = GetString(item, "type");
                    switch (type)
                    {
                        case "text":
                            if (item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                            {
                                texts.Add(text.GetString() ?? string.Empty);
                            }

                            break;
                        case "image":
                            if (TryDecodeImage(item, out var image))
                            {
                                images.Add(image);
                            }

                            break;
                        case "resource":
                            MapResource(item, texts, images);
                            break;
                    }
                }
            }
        }

        var output = string.Join("\n", texts);
        if (output.Length == 0 && structured is { } structuredValue)
        {
            // Pure structured responses still need a bounded text representation for models and
            // existing string-returning script contracts; the structured value stays in RawOutput.
            var json = structuredValue.GetRawText();
            output = json.Length <= MaxStructuredFallbackChars
                ? json
                : json[..MaxStructuredFallbackChars] +
                  $"\n[structured content truncated: {json.Length - MaxStructuredFallbackChars} chars omitted]";
        }

        return new ToolResult(
            output,
            isError,
            images.Count > 0 ? images : null,
            RawOutput: structured);
    }

    private static void MapResource(JsonElement item, List<string> texts, List<ImagePart> images)
    {
        var resource = item;
        if (item.TryGetProperty("resource", out var inner) && inner.ValueKind == JsonValueKind.Object)
        {
            resource = inner;
        }

        if (resource.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
        {
            texts.Add(text.GetString() ?? string.Empty);
            return;
        }

        if (resource.TryGetProperty("blob", out var blob) && blob.ValueKind == JsonValueKind.String)
        {
            var mime = GetString(resource, "mimeType") ?? GetString(item, "mimeType");
            if (!string.IsNullOrEmpty(mime) &&
                mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                TryDecodeBase64(blob.GetString(), mime, out var image))
            {
                images.Add(image);
                return;
            }
        }

        var uri = GetString(resource, "uri");
        if (!string.IsNullOrEmpty(uri))
        {
            texts.Add(uri);
        }
    }

    private static bool TryDecodeImage(JsonElement item, out ImagePart image)
    {
        image = null!;
        var data = GetString(item, "data");
        if (string.IsNullOrEmpty(data))
        {
            return false;
        }

        var mime = GetString(item, "mimeType") ?? GetString(item, "mime_type") ?? "image/png";
        return TryDecodeBase64(data, mime, out image);
    }

    private static bool TryDecodeBase64(string? data, string mime, out ImagePart image)
    {
        image = null!;
        if (string.IsNullOrEmpty(data))
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(data);
            image = new ImagePart(mime, bytes);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Summarize(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            return result.ValueKind.ToString();
        }

        var server = result.TryGetProperty("serverInfo", out var info) &&
                     info.ValueKind == JsonValueKind.Object
            ? GetString(info, "name")
            : null;
        return server ?? "object";
    }

    private async Task<JsonElement> RequestCoreAsync(string method, JsonElement? parameters, CancellationToken ct, int timeoutMs = 0)
    {
        var effectiveTimeoutMs = timeoutMs > 0 ? timeoutMs : _timeoutMs;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(effectiveTimeoutMs);
        try
        {
            return await _transport.RequestAsync(method, parameters, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException($"MCP request '{method}' cancelled.", ct);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"MCP request '{method}' timed out after {effectiveTimeoutMs} ms.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _trace.Log("mcp", $"Transport dispose error: {ex.Message}");
        }
    }
}
