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
    /// SSRF guard switch. Defaults to true; tests may disable it to point at a local stub server.
    /// </summary>
    public static bool BlockPrivateNetworks { get; set; } = true;

    private static readonly Lazy<HttpClient> SharedClient = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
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
            return (b[0] & 0xFE) == 0xFC ||
                   (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) ||
                   b[0] == 0xFF;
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
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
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
        await using (var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        {
            var chunk = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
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

        var bytes = ms.ToArray();
        if (truncated)
        {
            bytes = TrimIncompleteUtf8Tail(bytes);
        }

        var body = Decode(bytes, charset);
        return new FetchResponse((int)response.StatusCode, contentType, charset, body, truncated);
    }

    private static byte[] TrimIncompleteUtf8Tail(byte[] bytes)
    {
        var length = bytes.Length;
        if (length == 0)
        {
            return bytes;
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
            return bytes;
        }

        var lead = bytes[i];
        var expected = lead < 0x80 ? 1 : (lead & 0xE0) == 0xC0 ? 2 : (lead & 0xF0) == 0xE0 ? 3 : (lead & 0xF8) == 0xF0 ? 4 : 1;
        if (expected == 1)
        {
            return bytes;
        }

        var available = length - i;
        if (available < expected)
        {
            var trimmed = new byte[i];
            Array.Copy(bytes, trimmed, i);
            return trimmed;
        }

        return bytes;
    }

    public static string Decode(byte[] bytes, string? headerCharset)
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
            var prefix = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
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
            bytes = TrimIncompleteUtf8Tail(bytes);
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

    /// <summary>Convert HTML to readable markdown (default) or plain text.</summary>
    public static string HtmlToText(string html, bool markdown)
    {
        if (string.IsNullOrEmpty(html))
        {
            return string.Empty;
        }

        try
        {
            return HtmlToTextCore(html, markdown);
        }
        catch (RegexMatchTimeoutException)
        {
            // Adversarial input: fall back to a linear tag-stripping pass rather than hanging.
            return FallbackStripHtml(html);
        }
    }

    private static string HtmlToTextCore(string html, bool markdown)
    {
        var text = html.Replace("\r\n", "\n").Replace('\r', '\n');

        // Strip controls used by our placeholders first so page content cannot forge them.
        if (text.Contains('\u0000') || text.Contains('\u0001'))
        {
            text = text.Replace("\u0000", string.Empty).Replace("\u0001", string.Empty);
        }

        // Clean comments/scripts before extracting <pre> so commented-out code never leaks.
        text = CommentRegex().Replace(text, string.Empty);
        text = ScriptStyleRegex().Replace(text, string.Empty);

        // Preserve <pre> blocks in placeholders so code formatting survives whitespace cleanup.
        var pres = new List<string>();
        if (markdown)
        {
            text = PreBlockRegex().Replace(text, m =>
            {
                var code = WebUtility.HtmlDecode(TagRegex().Replace(m.Groups[1].Value, string.Empty)).Trim('\n');
                pres.Add("```\n" + code + "\n```");
                return $"\n\n\u0001PRE{pres.Count - 1}\u0001\n\n";
            });
            text = LinkRegex().Replace(text, m =>
            {
                var href = m.Groups[1].Value.Trim();
                var label = StripTags(m.Groups[2].Value).Trim();
                if (label.Length == 0)
                {
                    label = href;
                }

                return href.Length == 0 ? label : $"[{label}]({href})";
            });
            text = ImageTagRegex().Replace(text, m =>
            {
                var tag = m.Value;
                var src = ExtractAttribute(tag, "src");
                var alt = ExtractAttribute(tag, "alt");
                return src.Length == 0 ? alt : $"![{alt}]({src})";
            });
            text = HeadingRegex().Replace(text, m =>
            {
                var level = m.Groups[1].Value[0] - '0';
                var inner = StripTags(m.Groups[2].Value).Trim();
                return $"\n\n{new string('#', level)} {inner}\n\n";
            });
            text = HorizontalRuleRegex().Replace(text, "\n\n---\n\n");
            text = ListItemRegex().Replace(text, m =>
            {
                var inner = StripTags(m.Groups[1].Value).Trim();
                return "\n- " + inner;
            });
            text = BoldRegex().Replace(text, m => $"**{m.Groups[2].Value.Trim()}**");
            text = ItalicRegex().Replace(text, m => $"*{m.Groups[2].Value.Trim()}*");
            text = InlineCodeRegex().Replace(text, m => $"`{m.Groups[1].Value.Trim()}`");
        }
        else
        {
            text = PreBlockRegex().Replace(text, m => "\n\n" + WebUtility.HtmlDecode(TagRegex().Replace(m.Groups[1].Value, string.Empty)).Trim() + "\n\n");
            text = ListItemRegex().Replace(text, m => "\n- " + StripTags(m.Groups[1].Value).Trim());
        }

        text = BreakRegex().Replace(text, "\n");
        text = BlockEndRegex().Replace(text, "\n\n");
        text = TagRegex().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = text.Replace("\u00a0", " ");

        var lines = text.Split('\n');
        var sb = new StringBuilder(text.Length);
        var blankRun = 0;
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            if (line.Length == 0)
            {
                blankRun++;
                if (blankRun > 1)
                {
                    continue;
                }
            }
            else
            {
                blankRun = 0;
            }

            sb.Append(line).Append('\n');
        }

        text = sb.ToString().Trim();
        for (var i = 0; i < pres.Count; i++)
        {
            text = text.Replace($"\u0001PRE{i}\u0001", pres[i]);
        }

        return text;
    }

    private static string ExtractAttribute(string tag, string name)
    {
        foreach (Match attr in AttributeRegex().Matches(tag))
        {
            if (attr.Groups[1].Value.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return (attr.Groups[2].Success ? attr.Groups[2].Value : attr.Groups[3].Success ? attr.Groups[3].Value : attr.Groups[4].Value).Trim();
            }
        }

        return string.Empty;
    }

    private static string FallbackStripHtml(string html)
    {
        var sb = new StringBuilder(html.Length);
        var inTag = false;
        foreach (var c in html)
        {
            if (c == '<')
            {
                inTag = true;
                continue;
            }

            if (c == '>')
            {
                inTag = false;
                continue;
            }

            if (!inTag)
            {
                sb.Append(c);
            }
        }

        var text = WebUtility.HtmlDecode(sb.ToString());
        return CapOutput(text.Trim());
    }

    public static string StripTags(string html) => TagRegex().Replace(html, string.Empty);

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

    [GeneratedRegex("<pre[^>]*>(.*?)</pre>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex PreBlockRegex();

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex CommentRegex();

    [GeneratedRegex("<(script|style|noscript|svg|template)[^>]*>.*?</\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex("<a\\b[^>]*\\bhref\\s*=\\s*[\"']([^\"']*)[\"'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex LinkRegex();

    [GeneratedRegex("<img\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex ImageTagRegex();

    [GeneratedRegex("([A-Za-z_:][-A-Za-z0-9_:.]*)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s\"'=<>`]+))", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AttributeRegex();

    [GeneratedRegex("<h([1-6])[^>]*>(.*?)</h\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex("<hr\\b[^>]*>", RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex("<li[^>]*>(.*?)</li>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex ListItemRegex();

    [GeneratedRegex("<(strong|b)(?:\\s[^>]*)?>(.*?)</\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex BoldRegex();

    [GeneratedRegex("<(em|i)(?:\\s[^>]*)?>(.*?)</\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex ItalicRegex();

    [GeneratedRegex("<code[^>]*>(.*?)</code>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex("<br\\s*/?>", RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex BreakRegex();

    [GeneratedRegex("</(p|div|section|article|tr|table|ul|ol|header|footer|main|aside|nav|blockquote|h[1-6])>", RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex BlockEndRegex();

    [GeneratedRegex("<[^>]+>", RegexOptions.None, RegexTimeoutMs)]
    private static partial Regex TagRegex();

    [GeneratedRegex("<meta[^>]+charset\\s*=\\s*[\"']?([A-Za-z0-9._-]+)", RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex MetaCharsetRegex();
}
