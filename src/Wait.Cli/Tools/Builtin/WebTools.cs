using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wait.Cli.Tools.Builtin;

/// <summary>Shared HTTP + HTML helpers for the read-only network tools (webfetch / websearch).</summary>
internal static partial class WebTools
{
    public const int MaxFetchBytes = 2 * 1024 * 1024;
    public const int MaxOutputChars = 100_000;
    public const int MaxRedirects = 5;

    /// <summary>
    /// SSRF guard switch scoped per async execution context (defaults to true) so parallel tests
    /// toggling it for local stub servers cannot race each other.
    /// </summary>
    private static readonly AsyncLocal<bool?> BlockPrivateNetworksLocal = new();

    public static bool BlockPrivateNetworks
    {
        get => BlockPrivateNetworksLocal.Value ?? true;
        set => BlockPrivateNetworksLocal.Value = value;
    }

    private static readonly Lazy<HttpClient> SharedClient = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = ConnectAsync,
        };
        var client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "w8-agent/1.0");
        return client;
    });

    public static HttpClient DefaultClient => SharedClient.Value;

    public static HttpClient CreateClient(HttpMessageHandler handler) =>
        new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    internal sealed record FetchResponse(int StatusCode, string ContentType, string? Charset, string Body, bool Truncated);

    private static bool IsBlockableAddress(IPAddress address)
    {
        if (!BlockPrivateNetworks)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            // 0.0.0.0/8, 10.0.0.0/8, 100.64.0.0/10 (CGNAT), 127.0.0.0/8, 169.254.0.0/16,
            // 172.16.0.0/12, 192.168.0.0/16, 224.0.0.0/4 (multicast), 240.0.0.0/4 (reserved)
            return b[0] == 0 ||
                   b[0] == 10 ||
                   (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                   b[0] == 127 ||
                   (b[0] == 169 && b[1] == 254) ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   b[0] >= 224;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6Any))
            {
                return true;
            }

            var b = address.GetAddressBytes();
            // fc00::/7 (ULA), fe80::/10 (link-local), ff00::/8 (multicast)
            if ((b[0] & 0xFE) == 0xFC ||
                (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) ||
                b[0] == 0xFF)
            {
                return true;
            }

            // NAT64 well-known prefix 64:ff9b::/96 (RFC 6052) and local-use 64:ff9b:1::/48 (RFC 8215).
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B)
            {
                if (b[4] == 0x00 && b[5] == 0x01)
                {
                    return true;
                }

                if (b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0 &&
                    b[8] == 0 && b[9] == 0 && b[10] == 0 && b[11] == 0)
                {
                    return IsBlockableAddress(new IPAddress(b[12..16]));
                }
            }

            // 6to4 2002::/16 embeds an IPv4 address in bytes 2..5.
            if (b[0] == 0x20 && b[1] == 0x02)
            {
                return IsBlockableAddress(new IPAddress(b[2..6]));
            }

            // Deprecated IPv4-compatible IPv6 ::/96 embeds an IPv4 address in bytes 12..15.
            if (b[0] == 0 && b[1] == 0 && b[2] == 0 && b[3] == 0 &&
                b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0 &&
                b[8] == 0 && b[9] == 0 && b[10] == 0 && b[11] == 0)
            {
                return IsBlockableAddress(new IPAddress(b[12..16]));
            }

            return false;
        }

        return false;
    }

    private static bool IsBlockedHostName(string host)
    {
        if (!BlockPrivateNetworks)
        {
            return false;
        }

        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ValidateTargetUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        var host = uri.IdnHost;
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip))
        {
            return !IsBlockableAddress(ip);
        }

        return !IsBlockedHostName(host);
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        IPAddress[] addresses;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal))
        {
            addresses = [literal];
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }

        if (BlockPrivateNetworks && addresses.Any(IsBlockableAddress))
        {
            throw new HttpRequestException($"Blocked private or loopback network address for host '{host}'.");
        }

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
            {
                socket.Dispose();
                if (ex is OperationCanceledException)
                {
                    throw;
                }

                lastError = ex;
            }
        }

        throw new HttpRequestException($"Failed to connect to '{host}:{port}'.", lastError);
    }

    public static async Task<FetchResponse> FetchAsync(
        HttpClient client,
        Uri uri,
        string accept,
        TimeSpan timeout,
        int maxBytes,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var current = uri;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!ValidateTargetUri(current))
            {
                throw new HttpRequestException($"Blocked unsafe URL: {current}");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                Uri next;
                if (location.IsAbsoluteUri)
                {
                    next = location;
                }
                else if (!Uri.TryCreate(current, location, out var resolved))
                {
                    throw new HttpRequestException($"Blocked malformed redirect Location header: {location}");
                }
                else
                {
                    next = resolved;
                }
                if (current.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp)
                {
                    throw new HttpRequestException("Blocked HTTPS to HTTP redirect downgrade.");
                }

                if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                {
                    throw new HttpRequestException($"Blocked redirect to unsupported scheme: {next.Scheme}");
                }

                current = next;
                continue;
            }

            return await ReadResponseAsync(response, maxBytes, timeoutCts.Token).ConfigureAwait(false);
        }

        throw new HttpRequestException($"Too many redirects (max {MaxRedirects}).");
    }

    public static async Task<FetchResponse> PostAsync(
        HttpClient client,
        Uri uri,
        string jsonBody,
        string? bearerToken,
        string? apiKeyHeaderName,
        TimeSpan timeout,
        int maxBytes,
        CancellationToken ct)
    {
        if (!ValidateTargetUri(uri))
        {
            throw new HttpRequestException($"Blocked unsafe URL: {uri}");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Content = new StringContent(jsonBody, Encoding.UTF8);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (!string.IsNullOrWhiteSpace(apiKeyHeaderName))
        {
            if (!string.IsNullOrWhiteSpace(bearerToken))
            {
                request.Headers.TryAddWithoutValidation(apiKeyHeaderName, bearerToken);
            }
        }
        else if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        return await ReadResponseAsync(response, maxBytes, timeoutCts.Token).ConfigureAwait(false);
    }

    private static async Task<FetchResponse> ReadResponseAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        var charset = response.Content.Headers.ContentType?.CharSet;
        using var ms = new MemoryStream();
        var truncated = false;
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, 16 * 1024), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                var remaining = maxBytes - (int)ms.Length;
                if (read > remaining)
                {
                    if (remaining > 0)
                    {
                        ms.Write(chunk, 0, remaining);
                    }

                    truncated = true;
                    break;
                }

                ms.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        if (!ms.TryGetBuffer(out var segment))
        {
            throw new InvalidOperationException("Response buffer is not accessible.");
        }

        var bytes = segment.AsSpan(0, (int)ms.Length);
        if (truncated)
        {
            bytes = bytes[..TrimIncompleteUtf8TailLength(bytes)];
        }

        var body = DecodeSpan(bytes, charset);
        return new FetchResponse((int)response.StatusCode, contentType, charset, body, truncated);
    }

    private static int TrimIncompleteUtf8TailLength(ReadOnlySpan<byte> bytes)
    {
        var length = bytes.Length;
        if (length == 0)
        {
            return 0;
        }

        // Walk back over at most 3 trailing bytes of a split UTF-8 sequence.
        var i = length - 1;
        var continuation = 0;
        while (i >= 0 && continuation < 3 && (bytes[i] & 0xC0) == 0x80)
        {
            i--;
            continuation++;
        }

        if (i < 0)
        {
            return length;
        }

        var lead = bytes[i];
        var expected = lead < 0x80 ? 1 : (lead & 0xE0) == 0xC0 ? 2 : (lead & 0xF0) == 0xE0 ? 3 : (lead & 0xF8) == 0xF0 ? 4 : 1;
        if (expected == 1)
        {
            return length;
        }

        var available = length - i;
        return available < expected ? i : length;
    }

    public static string Decode(byte[] bytes, string? headerCharset) => DecodeSpan(bytes, headerCharset);

    private static string DecodeSpan(ReadOnlySpan<byte> bytes, string? headerCharset)
    {
        Encoding encoding = Encoding.UTF8;
        string? charset = headerCharset?.Trim().Trim('"', '\'');
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            charset = "utf-8";
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            charset = "utf-16";
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            charset = "utf-16BE";
        }

        if (string.IsNullOrWhiteSpace(charset))
        {
            var prefix = Encoding.ASCII.GetString(bytes[..Math.Min(bytes.Length, 4096)]);
            var m = MetaCharsetRegex().Match(prefix);
            if (m.Success)
            {
                charset = m.Groups[1].Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset);
            }
            catch (ArgumentException)
            {
                encoding = Encoding.UTF8;
            }
        }

        if (encoding.CodePage == Encoding.UTF8.CodePage)
        {
            bytes = bytes[..TrimIncompleteUtf8TailLength(bytes)];
        }

        var text = encoding.GetString(bytes);
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        return text;
    }

    public static string CapOutput(string text)
    {
        if (text.Length <= MaxOutputChars)
        {
            return text;
        }

        return text[..MaxOutputChars] + $"\n\n[Output truncated to {MaxOutputChars} characters.]";
    }

    public static bool LooksLikeHtml(string contentType, string body)
    {
        if (contentType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
            contentType.Contains("xhtml", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var trimmed = body.TrimStart();
        return trimmed.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    public static string Snippet(string body, int max = 500)
    {
        var trimmed = body.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + "...";
    }

    public static string TruncateText(string text, int max) =>
        text.Length <= max ? text : text[..max] + "...";

    public static string ParseHtmlEntities(string html) => WebUtility.HtmlDecode(html);

    private const int RegexTimeoutMs = 1000;

    [GeneratedRegex("<meta[^>]+charset\\s*=\\s*[\"']?([A-Za-z0-9._-]+)", RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex MetaCharsetRegex();
}
