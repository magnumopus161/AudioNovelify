using System.Diagnostics;
using System.Net;
using System.Text;
using AudioNovelify.Core;
using AudioNovelify.TtsResilience;
using Xunit;

namespace AudioNovelify.TtsResilience.Tests;

public sealed class ResilientTtsSenderTests
{
    // ------------------------------------------------------------------
    // Test doubles
    // ------------------------------------------------------------------

    private sealed class FakeClock
    {
        public List<TimeSpan> Waits { get; } = [];
        private TimeSpan _now;

        public Task SleepAsync(TimeSpan delay, CancellationToken ct)
        {
            Waits.Add(delay);
            _now += delay; // virtual time advances with every wait
            return Task.CompletedTask;
        }

        public TimeSpan Now() => _now;
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<int, HttpRequestMessage, HttpResponseMessage> _respond;

        public int SendCount;
        public readonly List<HttpRequestMessage> Requests = [];
        public List<TimeSpan> ObservedTimeouts { get; } = [];

        public ScriptedHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses)
        {
            _respond = (i, req) => responses[Math.Min(i, responses.Length - 1)](req);
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            var index = Interlocked.Increment(ref SendCount) - 1;
            lock (Requests)
                Requests.Add(request);

            using var timeoutTimer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var sw = Stopwatch.StartNew();
            try
            {
                return _respond(index, request);
            }
            finally
            {
                sw.Stop();
                lock (ObservedTimeouts)
                    ObservedTimeouts.Add(sw.Elapsed);
            }
        }
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        public int SendCount;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref SendCount);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    private static HttpResponseMessage OkBytes(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpResponseMessage Error(
        HttpStatusCode status, string body = "", TimeSpan? retryAfter = null)
    {
        var res = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (retryAfter is { } ra)
            res.Headers.Add("Retry-After", ((int)ra.TotalSeconds).ToString());
        return res;
    }

    private static HttpRequestMessage Post() =>
        new(HttpMethod.Post, "https://tts.example/v1/audio/speech");

    private static ScriptChunk Chunk() =>
        new(7, "ELENA", "Run!", "fear", 0.9, "Whisper.", "pending");

    private static ResilientTtsSender Sender(
        HttpMessageHandler handler, TtsResilienceOptions? options, FakeClock? clock) =>
        clock is null
            ? new ResilientTtsSender(new HttpClient(handler), options)
            : new ResilientTtsSender(new HttpClient(handler), options, clock.SleepAsync, clock.Now);

    private static TtsResilienceOptions FastOptions(int maxRetries = 2) => new()
    {
        MaxRetries = maxRetries,
        BaseBackoff = TimeSpan.FromSeconds(1),
        MinRequestInterval = TimeSpan.Zero,
    };

    // ------------------------------------------------------------------
    // Retry semantics
    // ------------------------------------------------------------------

    [Fact]
    public async Task Rate429_with_retry_after_retries_then_succeeds_and_honors_header()
    {
        var clock = new FakeClock();
        var handler = new ScriptedHandler(
            _ => Error((HttpStatusCode)429, "{\"detail\":\"slow down\"}", retryAfter: TimeSpan.FromSeconds(2)),
            _ => OkBytes([1, 2, 3]));
        var sender = Sender(handler, FastOptions(), clock);

        var wav = await sender.SendAsync(Post, "ElevenLabs TTS");

        Assert.Equal([1, 2, 3], wav);
        Assert.Equal(2, handler.SendCount);
        Assert.Equal([TimeSpan.FromSeconds(2)], clock.Waits); // Retry-After honored over backoff
    }

    [Fact]
    public async Task Server500_exhausts_retries_then_throws_server_failure()
    {
        var clock = new FakeClock();
        var handler = new ScriptedHandler(
            _ => Error(HttpStatusCode.InternalServerError, "boom"));
        var sender = Sender(handler, FastOptions(maxRetries: 2), clock);

        var ex = await Assert.ThrowsAsync<TtsRequestException>(
            () => sender.SendAsync(Post, "OpenAI TTS"));

        Assert.Equal(TtsFailureKind.Server, ex.Kind);
        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.Equal(3, handler.SendCount); // 1 initial + 2 retries
        Assert.Equal(
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)],
            clock.Waits); // exponential backoff
    }

    [Fact]
    public async Task Timeout_cancels_hung_request_and_retries_until_attempts_exhausted()
    {
        var clock = new FakeClock();
        var handler = new HangingHandler();
        var options = new TtsResilienceOptions
        {
            MaxRetries = 2,
            RequestTimeout = TimeSpan.FromMilliseconds(50),
            BaseBackoff = TimeSpan.FromMilliseconds(10),
            MinRequestInterval = TimeSpan.Zero,
        };
        var sender = Sender(handler, options, clock);

        var ex = await Assert.ThrowsAsync<TtsRequestException>(
            () => sender.SendAsync(Post, "Local TTS"));

        Assert.Equal(TtsFailureKind.Timeout, ex.Kind);
        Assert.Null(ex.StatusCode);
        Assert.Equal(3, handler.SendCount); // timeout retried on each attempt
        Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Auth401_is_not_retried_and_carries_auth_kind()
    {
        var clock = new FakeClock();
        var handler = new ScriptedHandler(
            _ => Error(HttpStatusCode.Unauthorized, "{\"detail\":\"invalid api key\"}"));
        var sender = Sender(handler, FastOptions(), clock);

        var ex = await Assert.ThrowsAsync<TtsRequestException>(
            () => sender.SendAsync(Post, "OpenAI TTS"));

        Assert.Equal(TtsFailureKind.Auth, ex.Kind);
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Equal(1, handler.SendCount); // never retried
        Assert.Empty(clock.Waits);
    }

    [Fact]
    public async Task Auth403_also_not_retried()
    {
        var clock = new FakeClock();
        var handler = new ScriptedHandler(
            _ => Error(HttpStatusCode.Forbidden, "quota exceeded"));
        var sender = Sender(handler, FastOptions(), clock);

        var ex = await Assert.ThrowsAsync<TtsRequestException>(
            () => sender.SendAsync(Post, "ElevenLabs TTS"));

        Assert.Equal(TtsFailureKind.Auth, ex.Kind);
        Assert.Equal(1, handler.SendCount);
        Assert.Empty(clock.Waits);
    }

    // ------------------------------------------------------------------
    // Error content
    // ------------------------------------------------------------------

    [Fact]
    public async Task Failure_message_includes_provider_label_and_response_body()
    {
        var clock = new FakeClock();
        var body = "{\"error\":{\"message\":\"insufficient_quota\"}}";
        var handler = new ScriptedHandler(
            _ => Error(HttpStatusCode.BadRequest, body));
        var sender = Sender(handler, FastOptions(), clock);

        var ex = await Assert.ThrowsAsync<TtsRequestException>(
            () => sender.SendAsync(Post, "OpenAI TTS"));

        Assert.Equal(TtsFailureKind.InvalidResponse, ex.Kind);
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Contains("OpenAI TTS", ex.Message);
        Assert.Contains("HTTP 400", ex.Message);
        Assert.Contains(body, ex.Message); // body lands in the message
        Assert.Equal(1, handler.SendCount); // 4xx is not retryable
    }

    [Fact]
    public async Task Failure_body_is_truncated_to_configured_limit()
    {
        var clock = new FakeClock();
        var longBody = new string('x', 500);
        var handler = new ScriptedHandler(
            _ => Error(HttpStatusCode.InternalServerError, longBody));
        var options = FastOptions(maxRetries: 0) with { MaxErrorBodyChars = 100 };
        var sender = Sender(handler, options, clock);

        var ex = await Assert.ThrowsAsync<TtsRequestException>(
            () => sender.SendAsync(Post, "Local TTS"));

        Assert.Contains(new string('x', 100), ex.Message);
        Assert.DoesNotContain(new string('x', 101), ex.Message);
        Assert.EndsWith("...", ex.Message);
    }

    [Fact]
    public async Task Exception_carries_the_chunk_being_rendered()
    {
        var clock = new FakeClock();
        var handler = new ScriptedHandler(
            _ => Error(HttpStatusCode.BadGateway, "upstream down"));
        var sender = Sender(handler, FastOptions(maxRetries: 0), clock);
        var chunk = Chunk();

        var ex = await Assert.ThrowsAsync<TtsRequestException>(
            () => sender.SendAsync(Post, "Local TTS", chunk: chunk));

        Assert.Same(chunk, ex.Chunk);
    }

    [Fact]
    public async Task Network_failure_maps_to_network_kind()
    {
        var clock = new FakeClock();
        var handler = new ThrowingHandler(new HttpRequestException("connection refused"));
        var sender = Sender(handler, FastOptions(maxRetries: 0), clock);

        var ex = await Assert.ThrowsAsync<TtsRequestException>(
            () => sender.SendAsync(Post, "Local TTS"));

        Assert.Equal(TtsFailureKind.Network, ex.Kind);
        Assert.Contains("connection refused", ex.Message);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_retried_or_reclassified()
    {
        var clock = new FakeClock();
        var handler = new HangingHandler();
        var options = new TtsResilienceOptions
        {
            MaxRetries = 2,
            RequestTimeout = Timeout.InfiniteTimeSpan,
            MinRequestInterval = TimeSpan.Zero,
        };
        var sender = Sender(handler, options, clock);
        using var cts = new CancellationTokenSource();

        var sendTask = sender.SendAsync(Post, "Local TTS", cts.Token);
        await Task.Delay(20);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sendTask);
        Assert.Equal(1, handler.SendCount);
        Assert.Empty(clock.Waits);
    }

    // ------------------------------------------------------------------
    // Rate limiter spacing
    // ------------------------------------------------------------------

    [Fact]
    public async Task Rate_gate_spaces_requests_by_minimum_interval()
    {
        var clock = new FakeClock();
        var handler = new ScriptedHandler(
            _ => OkBytes([9]), _ => OkBytes([9]), _ => OkBytes([9]));
        var options = new TtsResilienceOptions
        {
            MinRequestInterval = TimeSpan.FromMilliseconds(200),
        };
        var sender = Sender(handler, options, clock);

        for (var i = 0; i < 3; i++)
            await sender.SendAsync(Post, "Local TTS");

        Assert.Equal(3, handler.SendCount);
        // First pass is free; each subsequent send waits the full interval.
        Assert.Equal(
            [TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200)],
            clock.Waits);
    }

    [Fact]
    public async Task Rate_gate_disabled_when_interval_is_zero()
    {
        var clock = new FakeClock();
        var handler = new ScriptedHandler(_ => OkBytes([9]));
        var options = FastOptions();
        var sender = Sender(handler, options, clock);

        for (var i = 0; i < 4; i++)
            await sender.SendAsync(Post, "Local TTS");

        Assert.Equal(4, handler.SendCount);
        Assert.Empty(clock.Waits); // no gating delays at all
    }

    [Fact]
    public async Task Rate_gate_is_enabled_by_default_at_200ms()
    {
        var gate = new MinIntervalGate(new TtsResilienceOptions().MinRequestInterval);
        Assert.True(gate.Enabled);

        var disabled = new MinIntervalGate(TimeSpan.Zero);
        Assert.False(disabled.Enabled);
    }

    // ------------------------------------------------------------------
    // Retry-After safety rails
    // ------------------------------------------------------------------

    [Fact]
    public async Task Hostile_retry_after_is_capped()
    {
        var clock = new FakeClock();
        var handler = new ScriptedHandler(
            _ => Error((HttpStatusCode)503, "maintenance", retryAfter: TimeSpan.FromSeconds(3600)),
            _ => OkBytes([4]));
        var options = new TtsResilienceOptions
        {
            MaxRetries = 1,
            MaxRetryAfter = TimeSpan.FromSeconds(60),
            MinRequestInterval = TimeSpan.FromMilliseconds(200),
        };
        var sender = Sender(handler, options, clock);

        var wav = await sender.SendAsync(Post, "Local TTS");

        Assert.Equal([4], wav);
        // Only the retry wait is asserted: the capped Retry-After (60s),
        // not the hostile 3600. The first pass needs no gate wait.
        Assert.Equal([TimeSpan.FromSeconds(60)], clock.Waits);
    }

    [Fact]
    public async Task Retry_after_transform_is_applied_once_on_success()
    {
        var clock = new FakeClock();
        var handler = new ScriptedHandler(
            _ => Error(HttpStatusCode.ServiceUnavailable, "later"),
            _ => OkBytes([5, 6, 7]));
        var sender = Sender(handler, FastOptions(), clock);
        var calls = 0;

        var result = await sender.SendAsync(
            Post, "ElevenLabs TTS",
            transform: b => { calls++; return [.. b, (byte)0xFF]; });

        Assert.Equal([5, 6, 7, 0xFF], result);
        Assert.Equal(1, calls);
    }

    // ------------------------------------------------------------------
    // Taxonomy / policy
    // ------------------------------------------------------------------

    [Fact]
    public void RetriesFor_encodes_policy_per_failure_kind()
    {
        var options = new TtsResilienceOptions { MaxRetries = 2 };

        Assert.Equal(0, options.RetriesFor(TtsFailureKind.Auth));
        Assert.Equal(2, options.RetriesFor(TtsFailureKind.RateLimited));
        Assert.Equal(2, options.RetriesFor(TtsFailureKind.Server));
        Assert.Equal(2, options.RetriesFor(TtsFailureKind.Timeout));
        Assert.Equal(2, options.RetriesFor(TtsFailureKind.Network));
        Assert.Equal(0, options.RetriesFor(TtsFailureKind.InvalidResponse));
    }

    [Fact]
    public void Defaults_match_brief()
    {
        var options = new TtsResilienceOptions();

        Assert.Equal(2, options.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(120), options.RequestTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(200), options.MinRequestInterval);
    }

    private sealed class ThrowingHandler(Exception ex) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct) =>
            Task.FromException<HttpResponseMessage>(ex);
    }
}