using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Wait.Cli.Transport;

namespace Wait.Cli.Providers;

/// <summary>Retrying HTTP send and SSE stream open for provider clients.</summary>
internal static class ProviderTransport
{
    private const int DefaultMaxRetryAttempts = 3;
    private const int BaseRetryDelayMs = 100;
    private const int DefaultMaxRetryDelayMs = 30_000;

    public static Uri ParseUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            throw new ProviderRequestException($"Invalid provider URL: {value}");
        }

        return uri;
    }

    public static HttpContent CreateJsonContent(Action<Utf8JsonWriter> writeBody)
    {
        var content = new PooledJsonHttpContent(writeBody);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    public static HttpRequestMessage CreateRequest(
        ModelRequest request,
        Uri uri,
        HttpContent content,
        Action<HttpRequestMessage, HttpContent>? applyAuth = null)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
        applyAuth?.Invoke(message, content);

        var provider = request.Provider;
        if (!string.IsNullOrWhiteSpace(provider.PromptCacheSessionHeader) && !string.IsNullOrEmpty(request.SessionId))
        {
            SetHeader(message, content, provider.PromptCacheSessionHeader, request.SessionId);
        }

        if (provider.Headers is not null)
        {
            foreach (var header in provider.Headers)
            {
                if (!string.IsNullOrEmpty(header.Key))
                {
                    SetHeader(message, content, header.Key, header.Value);
                }
            }
        }

        return message;
    }

    public static void SetHeader(HttpRequestMessage request, HttpContent content, string name, string value)
    {
        request.Headers.Remove(name);
        if (request.Headers.TryAddWithoutValidation(name, value))
        {
            return;
        }

        content.Headers.Remove(name);
        content.Headers.TryAddWithoutValidation(name, value);
    }

    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient http,
        ModelRequest request,
        string? apiKey,
        Uri uri,
        Action<Utf8JsonWriter> writeBody,
        Action<HttpRequestMessage, HttpContent>? applyAuth,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        var timeoutMs = request.Provider.TimeoutMs;
        var maxAttempts = request.Provider.RetryAttempts is > 0 ? request.Provider.RetryAttempts.Value : DefaultMaxRetryAttempts;
        var maxDelayMs = request.Provider.RetryMaxDelayMs is >= 0 ? request.Provider.RetryMaxDelayMs.Value : DefaultMaxRetryDelayMs;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var content = CreateJsonContent(writeBody);
            using var message = CreateRequest(request, uri, content, applyAuth);
            using CancellationTokenSource? timeoutCts = timeoutMs is > 0
                ? new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Min(timeoutMs.Value, int.MaxValue)))
                : null;
            using CancellationTokenSource? linkedCts = timeoutCts is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            var attemptToken = linkedCts?.Token ?? ct;

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, attemptToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                var timeoutError = new ProviderRequestException("Provider request timed out", retryable: true, inner: ex);
                if (attempt < maxAttempts)
                {
                    await DelayRetryAsync(null, attempt, maxDelayMs, timeProvider, ct).ConfigureAwait(false);
                    continue;
                }

                throw timeoutError;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                var transportError = new ProviderRequestException($"Provider request failed: {ex.Message}", retryable: true, inner: ex);
                if (attempt < maxAttempts)
                {
                    await DelayRetryAsync(null, attempt, maxDelayMs, timeProvider, ct).ConfigureAwait(false);
                    continue;
                }

                throw transportError;
            }

            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            var status = (int)response.StatusCode;
            var retryAfterMs = ProviderErrorParser.ParseRetryAfter(response.Headers);
            if (ProviderErrorParser.IsRetryableStatus(status) && attempt < maxAttempts)
            {
                response.Dispose();
                await DelayRetryAsync(retryAfterMs, attempt, maxDelayMs, timeProvider, ct).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                var errorBody = await ProviderErrorParser.ReadErrorBodyAsync(response.Content, ct).ConfigureAwait(false);
                throw ProviderErrorParser.CreateHttpError(response, errorBody, apiKey);
            }
        }
    }

    public static async Task<Stream> OpenSseStreamAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return new RetryableStream(stream);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new ProviderRequestException("Provider request timed out", retryable: true, inner: ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new ProviderRequestException($"Provider stream failed: {ex.Message}", retryable: true, inner: ex);
        }
    }

    private static async Task DelayRetryAsync(int? retryAfterMs, int attempt, int maxDelayMs, TimeProvider timeProvider, CancellationToken ct)
    {
        long delayMs;
        if (retryAfterMs is >= 0)
        {
            delayMs = Math.Min(retryAfterMs.Value, maxDelayMs);
        }
        else
        {
            delayMs = Math.Min(maxDelayMs, (long)BaseRetryDelayMs << Math.Min(attempt - 1, 10));
        }

        if (delayMs > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), timeProvider, ct).ConfigureAwait(false);
        }
    }

    private sealed class PooledJsonHttpContent : HttpContent
    {
        private PooledByteBufferWriter? _buffer;
        private readonly int _length;

        public PooledJsonHttpContent(Action<Utf8JsonWriter> writeBody)
        {
            var buffer = new PooledByteBufferWriter(1024);
            try
            {
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writeBody(writer);
                }

                _length = buffer.WrittenCount;
                _buffer = buffer;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var buffer = Volatile.Read(ref _buffer) ?? throw new ObjectDisposedException(nameof(PooledJsonHttpContent));
            await stream.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Exchange(ref _buffer, null)?.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class RetryableStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return inner.Read(buffer, offset, count);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw Wrap(ex);
            }
        }

        public override int Read(Span<byte> buffer)
        {
            try
            {
                return inner.Read(buffer);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw Wrap(ex);
            }
        }

        public override int ReadByte()
        {
            try
            {
                return inner.ReadByte();
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw Wrap(ex);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw Wrap(ex);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
            => base.DisposeAsync();

        private static ProviderRequestException Wrap(Exception ex)
            => new($"Provider stream interrupted: {ex.Message}", retryable: true, inner: ex);
    }
}
