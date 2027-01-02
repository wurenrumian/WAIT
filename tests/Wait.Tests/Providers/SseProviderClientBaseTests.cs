using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

public sealed class SseProviderClientBaseTests
{
    private sealed class TestStreamClient(HttpClient http, TimeProvider? timeProvider = null) : SseProviderClientBase(http, timeProvider ?? TimeProvider.System)
    {
        protected override string Api => "test-api";

        protected override string DefaultBaseUrl => "https://api.test/v1";

        protected override string BuildEndpoint(ModelRequest request, string baseUrl)
            => baseUrl + "/stream/" + (request.SessionId ?? "none");

        protected override void ApplyAuth(HttpRequestMessage request, HttpContent content, string? apiKey)
        {
            if (apiKey is not null)
            {
                ProviderTransport.SetHeader(request, content, "Authorization", "Bearer " + apiKey);
            }
        }

        protected override void WriteRequestBody(Utf8JsonWriter writer, ModelRequest request)
        {
            writer.WriteStartObject();
            writer.WriteString("model", ProviderAuth.RawModelId(request));
            writer.WriteEndObject();
        }

        protected override IProviderStreamSession CreateSession() => new Session();

        private sealed class Session : IProviderStreamSession
        {
            public void ProcessSseEvent(SseEvent sse, JsonElement root, List<ModelStreamEvent> events)
            {
                if (root.TryGetProperty("error", out var error))
                {
                    throw ProviderErrorParser.CreateStreamError(error);
                }

                var text = ProviderJsonHelpers.TryGetString(root, "text");
                if (!string.IsNullOrEmpty(text))
                {
                    events.Add(new TextDeltaEvent(text));
                }

                if (sse.Event is not null)
                {
                    events.Add(new ThoughtDeltaEvent(sse.Event));
                }
            }

            public void Complete(List<ModelStreamEvent> events, bool sawDoneMarker)
                => events.Add(new CompletedEvent("end_turn"));
        }
    }

    private static ModelRequest Request(
        string? sessionId = "sess-1",
        string? apiKey = "sk-test",
        string? auth = null,
        string? baseUrl = "https://api.test/v1",
        string? apiKeyEnv = null)
        => ProviderFixtures.Request(
            "test-api",
            [ProviderFixtures.User("hi")],
            sessionId: sessionId,
            provider: ProviderFixtures.Provider(
                "test-api",
                baseUrl: baseUrl,
                auth: auth,
                apiKey: apiKey,
                apiKeyEnv: apiKeyEnv));

    [Fact]
    public async Task StreamAsync_AppliesEndpointAuthBodyAndProcessesAllSseFrames()
    {
        var sse = new StringBuilder()
            .Append("event: ev1\n")
            .Append("data: {\"text\":\"hi\"}\n\n")
            .Append("data: [1,2]\n\n")
            .Append("data:   \n\n")
            .Append("data: {\"text\":\"there\"}\n\n")
            .Append("data: [DONE]\n\n")
            .ToString();
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(sse));
        using var http = new HttpClient(handler);
        var client = new TestStreamClient(http);

        var events = await ProviderFixtures.CollectAsync(client.StreamAsync(Request()));

        Assert.Equal(
            [
                new TextDeltaEvent("hi"),
                new ThoughtDeltaEvent("ev1"),
                new TextDeltaEvent("there"),
                new CompletedEvent("end_turn"),
            ],
            events);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("https://api.test/v1/stream/sess-1", captured.Uri.ToString());
        Assert.Equal("Bearer sk-test", captured.Header("Authorization"));
        Assert.Equal("{\"model\":\"model-1\"}", captured.Body);
    }

    [Fact]
    public async Task StreamAsync_EmptyResponse_StillInvokesSessionCompletion()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
        using var http = new HttpClient(handler);
        var client = new TestStreamClient(http);

        var events = await ProviderFixtures.CollectAsync(client.StreamAsync(Request()));

        Assert.Equal([new CompletedEvent("end_turn")], events);
    }

    [Fact]
    public async Task StreamAsync_MalformedSseJson_IncludesProviderLabel()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(TestHttp.SseData("{not json")));
        using var http = new HttpClient(handler);
        var client = new TestStreamClient(http);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(client.StreamAsync(Request())));

        Assert.Contains("Invalid JSON", ex.Message);
        Assert.Contains(ProviderFixtures.ProviderName, ex.Message);
    }

    [Fact]
    public async Task StreamAsync_StreamErrorEvent_IsThrownAsProviderRequestException()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(
            TestHttp.SseData("{\"error\":{\"message\":\"rate limited\",\"code\":\"rate_limit_exceeded\"}}")));
        using var http = new HttpClient(handler);
        var client = new TestStreamClient(http);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(client.StreamAsync(Request())));

        Assert.Contains("rate limited", ex.Message);
        Assert.Equal("rate_limit_exceeded", ex.ErrorCode);
        Assert.True(ex.Retryable);
    }

    [Fact]
    public async Task StreamAsync_RetriesRetryableStatus_AndReplaysSameBodyWithAuth()
    {
        var attempts = 0;
        var sse = TestHttp.SseData("{\"text\":\"ok\"}", "[DONE]");
        var handler = new FakeHttpHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                return TestHttp.Json(
                    "{\"error\":{\"message\":\"slow down\"}}",
                    (HttpStatusCode)429,
                    response => response.Headers.TryAddWithoutValidation("retry-after-ms", "0"));
            }

            return TestHttp.Sse(sse);
        });
        using var http = new HttpClient(handler);
        var client = new TestStreamClient(http);

        var events = await ProviderFixtures.CollectAsync(client.StreamAsync(Request()));

        Assert.Equal([new TextDeltaEvent("ok"), new CompletedEvent("end_turn")], events);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
        Assert.Equal("Bearer sk-test", handler.Requests[1].Header("Authorization"));
    }

    [Fact]
    public async Task StreamAsync_HttpErrorBody_IsScrubbedAndBounded()
    {
        const string apiKey = "sk-live-secret-123";
        var huge = new string('z', 40_000);
        var handler = new FakeHttpHandler(_ => TestHttp.Json(
            "{\"error\":{\"message\":\"bad key " + apiKey + " \"}}",
            HttpStatusCode.Unauthorized));
        using var http = new HttpClient(handler);
        var client = new TestStreamClient(http);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(client.StreamAsync(Request(apiKey: apiKey))));

        Assert.Equal(401, ex.StatusCode);
        Assert.True(ex.IsAuthenticationFailure);
        Assert.DoesNotContain(apiKey, ex.Message);
        Assert.Contains("[REDACTED]", ex.Message);

        var hugeHandler = new FakeHttpHandler(_ => TestHttp.Json(huge, HttpStatusCode.Unauthorized));
        using var hugeHttp = new HttpClient(hugeHandler);
        var hugeClient = new TestStreamClient(hugeHttp);
        var hugeEx = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(hugeClient.StreamAsync(Request())));
        Assert.True(hugeEx.Message.Length < 400);
    }

    [Fact]
    public async Task StreamAsync_MidStreamIoException_IsWrappedAsRetryable()
    {
        var sse = TestHttp.SseData("{\"text\":\"partial\"}");
        var handler = new FakeHttpHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FailingStream(Encoding.UTF8.GetBytes(sse))),
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return response;
        });
        using var http = new HttpClient(handler);
        var client = new TestStreamClient(http);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(client.StreamAsync(Request())));

        Assert.True(ex.Retryable);
        Assert.IsType<IOException>(ex.InnerException);
        Assert.Contains("stream interrupted", ex.Message);
    }

    [Fact]
    public async Task StreamAsync_InvalidBaseUrl_ThrowsBeforeSending()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
        using var http = new HttpClient(handler);
        var client = new TestStreamClient(http);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(
            async () => await ProviderFixtures.CollectAsync(client.StreamAsync(Request(baseUrl: "not a url", auth: "none"))));

        Assert.Contains("Invalid provider URL", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task StreamAsync_MissingApiKey_ThrowsBeforeSending()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
        using var http = new HttpClient(handler);
        var client = new TestStreamClient(http);
        var envVar = "WAIT_TEST_BASE_MISSING_" + Guid.NewGuid().ToString("N");

        var ex = await Assert.ThrowsAsync<MissingApiKeyException>(
            async () => await ProviderFixtures.CollectAsync(
                client.StreamAsync(Request(apiKey: null, apiKeyEnv: envVar))));

        Assert.Equal(envVar, ex.EnvVar);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task StreamAsync_AlreadyCanceledToken_DoesNotSend()
    {
        var handler = new FakeHttpHandler(_ => TestHttp.Sse(string.Empty));
        using var http = new HttpClient(handler);
        var client = new TestStreamClient(http);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await ProviderFixtures.CollectAsync(client.StreamAsync(Request(), cts.Token)));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TimeoutStream_FirstEventAndIdleTimeouts_FireFromTimeProvider()
    {
        var clock = new FiringTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var hanging = new HangingStream([]);
        await using var stream = new ProviderStreamTimeoutStream(
            hanging,
            clock,
            ProviderStreamTimeouts.FirstEvent,
            ProviderStreamTimeouts.Idle);
        var buffer = new byte[64];
        var firstRead = stream.ReadAsync(buffer).AsTask();
        await hanging.Started.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(ProviderStreamTimeouts.FirstEvent + TimeSpan.FromSeconds(1));

        var firstEx = await Assert.ThrowsAsync<ProviderRequestException>(() => firstRead);
        Assert.Contains("first event", firstEx.Message, StringComparison.OrdinalIgnoreCase);

        var initial = Encoding.UTF8.GetBytes("data: hi\n\n");
        var hangingAfterEvent = new HangingStream(initial);
        var clock2 = new FiringTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        await using var stream2 = new ProviderStreamTimeoutStream(
            hangingAfterEvent,
            clock2,
            ProviderStreamTimeouts.FirstEvent,
            ProviderStreamTimeouts.Idle);
        Assert.Equal(initial.Length, await stream2.ReadAsync(buffer));
        stream2.MarkFirstEvent();
        var idleRead = stream2.ReadAsync(buffer).AsTask();
        await hangingAfterEvent.Started.WaitAsync(TimeSpan.FromSeconds(5));
        clock2.Advance(ProviderStreamTimeouts.Idle + TimeSpan.FromSeconds(1));

        var idleEx = await Assert.ThrowsAsync<ProviderRequestException>(() => idleRead);
        Assert.Contains("idle", idleEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TimeoutStream_ConsumerDelayBetweenReads_DoesNotCountAsIdle()
    {
        var clock = new FiringTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var hanging = new HangingStream(Encoding.UTF8.GetBytes("first"));
        await using var stream = new ProviderStreamTimeoutStream(
            hanging,
            clock,
            ProviderStreamTimeouts.FirstEvent,
            ProviderStreamTimeouts.Idle);
        var buffer = new byte[64];
        Assert.Equal(5, await stream.ReadAsync(buffer));
        stream.MarkFirstEvent();

        // The consumer holds the event for longer than the idle budget before pulling again.
        clock.Advance(ProviderStreamTimeouts.Idle + TimeSpan.FromMinutes(1));

        var read = stream.ReadAsync(buffer).AsTask();
        await hanging.Started.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(read.IsCompleted);
        clock.Advance(ProviderStreamTimeouts.Idle - TimeSpan.FromSeconds(1));
        await Task.Yield();
        Assert.False(read.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(2));
        var ex = await Assert.ThrowsAsync<ProviderRequestException>(() => read);
        Assert.Contains("idle", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TimeoutStream_OuterCancellationWinsOverTimeout()
    {
        var clock = new FiringTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var hanging = new HangingStream([]);
        await using var stream = new ProviderStreamTimeoutStream(
            hanging,
            clock,
            ProviderStreamTimeouts.FirstEvent,
            ProviderStreamTimeouts.Idle);
        using var cts = new CancellationTokenSource();
        var read = stream.ReadAsync(new byte[64], cts.Token).AsTask();
        await hanging.Started.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    [Fact]
    public async Task StreamAsync_FirstEventTimeout_IsEnforcedThroughBaseClient()
    {
        var clock = new FiringTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var hanging = new HangingStream([]);
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(hanging)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") },
            },
        });
        using var http = new HttpClient(handler);
        var client = new TestStreamClient(http, clock);
        var collect = ProviderFixtures.CollectAsync(client.StreamAsync(Request()));
        await hanging.Started.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(ProviderStreamTimeouts.FirstEvent + TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(() => collect);
        Assert.Contains("first event", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class HangingStream(byte[] initial) : Stream
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _position;

        public Task Started => _started.Task;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < initial.Length)
            {
                var count = Math.Min(buffer.Length, initial.Length - _position);
                initial.AsSpan(_position, count).CopyTo(buffer.Span);
                _position += count;
                return count;
            }

            _started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingStream(byte[] initial) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < initial.Length)
            {
                var count = Math.Min(buffer.Length, initial.Length - _position);
                initial.AsSpan(_position, count).CopyTo(buffer.Span);
                _position += count;
                return ValueTask.FromResult(count);
            }

            throw new IOException("connection reset");
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_position < initial.Length)
            {
                var n = Math.Min(count, initial.Length - _position);
                initial.AsSpan(_position, n).CopyTo(buffer.AsSpan(offset, n));
                _position += n;
                return Task.FromResult(n);
            }

            throw new IOException("connection reset");
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
