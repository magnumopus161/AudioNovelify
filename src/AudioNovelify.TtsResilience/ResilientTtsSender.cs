using System.Diagnostics;
using System.Globalization;
using System.Net;
using AudioNovelify.Core;

namespace AudioNovelify.TtsResilience;

/// <summary>
/// Resilient HTTP sender for TTS providers: retry with exponential backoff on
/// 429/5xx/timeout, Retry-After honored when present, a per-request timeout via
/// linked CancellationTokenSource, a minimum-interval rate gate, and a stable
/// failure taxonomy on <see cref="TtsRequestException"/>.
/// </summary>
/// <remarks>
/// This is a drop-in hardening layer the existing TtsGateway delegates its
/// transport calls to (see integration-notes.md). The gateway's per-provider
/// payload construction and response handling are untouched; only the send +
/// error-surfacing path is routed through here, so the response body now lands
/// in every failure message for every provider.
/// </remarks>
public sealed class ResilientTtsSender
{
    private readonly HttpClient _http;
    private readonly TtsResilienceOptions _options;
    private readonly MinIntervalGate _gate;
    private readonly Func<TimeSpan, CancellationToken, Task> _sleepAsync;

    public ResilientTtsSender(HttpClient http, TtsResilienceOptions? options = null)
    {
        _http = http;
        _options = options ?? new TtsResilienceOptions();
        _sleepAsync = Task.Delay;
        _gate = new MinIntervalGate(_options.MinRequestInterval);
    }

    /// <summary>
    /// Test seam: routes both the backoff sleep and the rate-gate wait through
    /// a fake clock so suites assert exact delays without waiting in real time.
    /// </summary>
    internal ResilientTtsSender(
        HttpClient http,
        TtsResilienceOptions? options,
        Func<TimeSpan, CancellationToken, Task> sleepAsync)
    {
        _http = http;
        _options = options ?? new TtsResilienceOptions();
        _sleepAsync = sleepAsync;
        _gate = new MinIntervalGate(_options.MinRequestInterval, sleepAsync);
    }

    /// <summary>
    /// Test seam: puts the rate gate on a virtual clock that advances by the
    /// duration of each fake wait, so spacing assertions are exact and instant.
    /// </summary>
    internal ResilientTtsSender(
        HttpClient http,
        TtsResilienceOptions? options,
        Func<TimeSpan, CancellationToken, Task> sleepAsync,
        Func<TimeSpan> virtualClock)
        : this(http, options, sleepAsync)
    {
        RateGate.TestClock = virtualClock;
    }

    /// <summary>
    /// The minimum-interval gate this sender uses. Exposed so wiring code can
    /// share one gate across several senders pointed at the same endpoint.
    /// </summary>
    public MinIntervalGate RateGate => _gate;

    public TtsResilienceOptions Options => _options;

    /// <summary>
    /// Sends the request with retries/backoff and returns the success response
    /// with the body already buffered (so the response is reusable after the
    /// caller disposes its scope). Throws <see cref="TtsRequestException"/>
    /// with a <see cref="TtsFailureKind"/> when every attempt fails.
    /// </summary>
    /// <param name="createRequest">
    /// Builds a fresh HttpRequestMessage per attempt. A factory (not a single
    /// instance) because a disposed/reused request cannot be resent.
    /// </param>
    /// <param name="context">Provider label used in error messages.</param>
    /// <param name="chunk">Chunk being rendered, attached to the exception when set.</param>
    /// <param name="transform">
    /// Optional post-success transform (e.g. ElevenLabs raw PCM to WAV).
    /// Applied once, after the final successful response.
    /// </param>
    public async Task<byte[]> SendAsync(
        Func<HttpRequestMessage> createRequest,
        string context,
        CancellationToken ct = default,
        ScriptChunk? chunk = null,
        Func<byte[], byte[]>? transform = null)
    {
        var attempts = 0;
        TtsFailureKind lastKind = TtsFailureKind.Network;
        Exception? lastError = null;
        var retryAfterHint = (TimeSpan?)null;

        while (true)
        {
            attempts++;
            retryAfterHint = null;

            await _gate.WaitAsync(ct).ConfigureAwait(false);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (_options.RequestTimeout != Timeout.InfiniteTimeSpan)
                linked.CancelAfter(_options.RequestTimeout);

            try
            {
                using var req = createRequest();
                using var res = await _http.SendAsync(req, linked.Token).ConfigureAwait(false);

                if (res.IsSuccessStatusCode)
                {
                    var body = await res.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
                    return transform is null ? body : transform(body);
                }

                var bodyText = await SafeReadBodyAsync(res, linked.Token).ConfigureAwait(false);
                var kind = ClassifyStatus(res.StatusCode);
                lastKind = kind;
                lastError = BuildStatusException(res, bodyText, context, chunk);

                // Retry-After is defined for 429 and 503; some providers send
                // it on other 5xx too. Always parse it when the header is there.
                retryAfterHint = TryParseRetryAfter(res);

                Trace.TraceWarning(
                    $"TTS attempt {attempts} failed ({context}): HTTP {(int)res.StatusCode} [{kind}]");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Caller-initiated cancellation: never retry, never reclassify.
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // Linked per-request timeout fired.
                lastKind = TtsFailureKind.Timeout;
                lastError = new TtsRequestException(
                    TtsFailureKind.Timeout, $"{context} timed out after {_options.RequestTimeout.TotalSeconds:0}s.",
                    null, chunk, ex);
                Trace.TraceWarning($"TTS attempt {attempts} failed ({context}): timeout");
            }
            catch (HttpRequestException ex)
            {
                lastKind = TtsFailureKind.Network;
                lastError = new TtsRequestException(
                    TtsFailureKind.Network, $"{context} request failed: {ex.Message}", null, chunk, ex);
                Trace.TraceWarning($"TTS attempt {attempts} failed ({context}): {ex.Message}");
            }

            var retriesAllowed = _options.RetriesFor(lastKind);
            if (attempts - 1 >= retriesAllowed)
                break;

            var delay = ComputeBackoff(attempts, retryAfterHint);
            try
            {
                await _sleepAsync(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
        }

        // Out of attempts (or non-retryable kind): surface the last failure.
        Debug.Assert(lastError is not null, "loop exits only after a failure was recorded");
        throw lastError!;
    }

    private static TtsFailureKind ClassifyStatus(HttpStatusCode status)
    {
        var code = (int)status;
        if (code is 401 or 403)
            return TtsFailureKind.Auth;
        if (code == 429)
            return TtsFailureKind.RateLimited;
        if (code >= 500)
            return TtsFailureKind.Server;
        return TtsFailureKind.InvalidResponse;
    }

    private TtsRequestException BuildStatusException(
        HttpResponseMessage res,
        string body,
        string context,
        ScriptChunk? chunk)
    {
        var max = Math.Max(0, _options.MaxErrorBodyChars);
        if (body.Length > max)
            body = body[..max] + "...";
        var suffix = string.IsNullOrEmpty(body) ? "" : $": {body}";
        return new TtsRequestException(
            ClassifyStatus(res.StatusCode),
            $"{context} returned HTTP {(int)res.StatusCode}{suffix}",
            res.StatusCode,
            chunk);
    }

    private async Task<string> SafeReadBodyAsync(HttpResponseMessage res, CancellationToken ct)
    {
        try
        {
            return (await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Failed reading TTS error response: {ex.Message}");
            return "";
        }
    }

    private static TimeSpan? TryParseRetryAfter(HttpResponseMessage res)
    {
        if (!res.Headers.TryGetValues("Retry-After", out var values))
            return null;

        var raw = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        // Retry-After is either delta-seconds or an HTTP-date; the numeric
        // form is what real TTS providers send. Malformed values are ignored
        // (fall back to computed exponential backoff).
        if (long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            && seconds >= 0)
            return TimeSpan.FromSeconds(seconds);

        return null;
    }

    private TimeSpan ComputeBackoff(int attempt, TimeSpan? retryAfterHint)
    {
        // Exponential: attempt 1 -> BaseBackoff, attempt 2 -> 2x, ...
        var factor = Math.Pow(2, attempt - 1);
        var backoff = TimeSpan.FromTicks(Math.Min(
            TimeSpan.FromMilliseconds(_options.BaseBackoff.TotalMilliseconds * factor).Ticks,
            _options.MaxRetryAfter.Ticks));

        if (retryAfterHint is { } hint)
        {
            // Honor Retry-After when it is sane: never faster than the
            // computed backoff (a lazy "Retry-After: 0" cannot speed us up),
            // never slower than MaxRetryAfter (a hostile "Retry-After: 3600"
            // cannot freeze the batch).
            var capped = TimeSpan.FromTicks(Math.Min(hint.Ticks, _options.MaxRetryAfter.Ticks));
            return capped > backoff ? capped : backoff;
        }

        return backoff;
    }
}