using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wait.Cli.Tools.Builtin;

/// <summary>Shared HTTP + HTML helpers for the read-only network tools (webfetch / websearch).</summary>
internal static partial class WebTools
{
    public const int MaxFetchBytes = 2 * 1024 * 1024;
    public const int MaxOutputChars = 100_000;

    private static readonly Lazy<HttpClient> SharedClient = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
        };
        var client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "w8-agent/1.0");
        return client;
    });

    public static HttpClient DefaultClient => SharedClient.Value;

    public static HttpClient CreateClient(HttpMessageHandler handler) =>
        new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    internal sealed record FetchResponse(int StatusCode, string ContentType, string? Charset, string Body, bool Truncated);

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
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        request.Headers.TryAddWithoutValidation("User-Agent", "w8-agent/1.0");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        return await ReadResponseAsync(response, maxBytes, timeoutCts.Token).ConfigureAwait(false);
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
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Content = new StringContent(jsonBody, Encoding.UTF8);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        if (!string.IsNullOrWhiteSpace(apiKeyHeaderName) && !string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.TryAddWithoutValidation(apiKeyHeaderName, bearerToken);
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

        var body = Decode(ms.ToArray(), charset);
        return new FetchResponse((int)response.StatusCode, contentType, charset, body, truncated);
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

        return encoding.GetString(bytes);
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

        var text = html.Replace("\r\n", "\n").Replace('\r', '\n');

        // Preserve <pre> blocks in placeholders so code formatting survives whitespace cleanup.
        var pres = new List<string>();
        if (markdown)
        {
            text = PreBlockRegex().Replace(text, m =>
            {
                var code = WebUtility.HtmlDecode(TagRegex().Replace(m.Groups[1].Value, string.Empty)).Trim('\n');
                pres.Add("```\n" + code + "\n```");
                return $"\n\n\u0000PRE{pres.Count - 1}\u0000\n\n";
            });
            text = CommentRegex().Replace(text, string.Empty);
            text = ScriptStyleRegex().Replace(text, string.Empty);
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
            text = ImageRegex().Replace(text, m =>
            {
                var src = m.Groups[1].Value.Trim();
                var alt = m.Groups[2].Value.Trim();
                return src.Length == 0 ? alt : $"![{alt}]({src})";
            });
            text = HeadingRegex().Replace(text, m =>
            {
                var level = m.Groups[1].Value.Length;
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
            text = CommentRegex().Replace(text, string.Empty);
            text = ScriptStyleRegex().Replace(text, string.Empty);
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
            text = text.Replace($"\u0000PRE{i}\u0000", pres[i]);
        }

        return text;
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

    [GeneratedRegex("<pre[^>]*>(.*?)</pre>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PreBlockRegex();

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex CommentRegex();

    [GeneratedRegex("<(script|style|noscript|svg|template)[^>]*>.*?</\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex("<a\\b[^>]*\\bhref\\s*=\\s*[\"']([^\"']*)[\"'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LinkRegex();

    [GeneratedRegex("<img\\b[^>]*\\bsrc\\s*=\\s*[\"']([^\"']*)[\"'][^>]*\\balt\\s*=\\s*[\"']([^\"']*)[\"'][^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ImageRegex();

    [GeneratedRegex("<h([1-6])[^>]*>(.*?)</h\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex("<hr\\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex("<li[^>]*>(.*?)</li>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ListItemRegex();

    [GeneratedRegex("<(strong|b)(?:\\s[^>]*)?>(.*?)</\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BoldRegex();

    [GeneratedRegex("<(em|i)(?:\\s[^>]*)?>(.*?)</\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ItalicRegex();

    [GeneratedRegex("<code[^>]*>(.*?)</code>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex("<br\\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakRegex();

    [GeneratedRegex("</(p|div|section|article|tr|table|ul|ol|header|footer|main|aside|nav|blockquote|h[1-6])>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockEndRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex("<meta[^>]+charset\\s*=\\s*[\"']?([A-Za-z0-9._-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MetaCharsetRegex();
}
