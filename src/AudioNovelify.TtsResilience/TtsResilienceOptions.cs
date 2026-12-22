namespace AudioNovelify.TtsResilience;

/// <summary>
/// Knobs for the resilient TTS sender. Every field is optional; the defaults
/// are tuned for batch-render workloads against cloud providers.
/// </summary>
/// <param name="MaxRetries">
/// Retry attempts after the first failure. Default 2 (so at most 3 sends).
/// </param>
/// <param name="RequestTimeout">
/// Per-request timeout applied via a linked CancellationTokenSource so a hung
/// provider cannot stall the render loop. Applies per attempt, not per call.
/// Default 120 seconds. Set to <see cref="Timeout.InfiniteTimeSpan"/> to disable.
/// </param>
/// <param name="BaseBackoff">
/// First retry delay. Retry N uses BaseBackoff * 2^(N-1) (1s, 2s with the
/// default). A server-supplied Retry-After header replaces the computed delay
/// when present and sane (capped at <see cref="MaxRetryAfter"/>).
/// </param>
/// <param name="MaxRetryAfter">
/// Upper bound honored for a Retry-After value, so a hostile "Retry-After:
/// 3600" cannot freeze a batch. Default 60 seconds.
/// </param>
/// <param name="MinRequestInterval">
/// Minimum wall-clock spacing between outgoing requests through this sender
/// (token bucket with capacity 1). Default 200 ms. Zero disables the guard.
/// </param>
/// <param name="MaxErrorBodyChars">
/// How many characters of a failure response body are included in the
/// exception message. Default 240, matching the legacy EnsureSuccessAsync cap.
/// </param>
public sealed record TtsResilienceOptions
{
    public int MaxRetries { get; init; } = 2;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(120);

    public TimeSpan BaseBackoff { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan MinRequestInterval { get; init; } = TimeSpan.FromMilliseconds(200);

    public int MaxErrorBodyChars { get; init; } = 240;

    /// <summary>How many retry attempts are allowed for a given failure kind.</summary>
    /// <remarks>
    /// Auth failures never retry: hammering a rejected key just burns the
    /// batch. Rate-limit and server failures retry with backoff; timeouts
    /// retry because a hung response is often transient at cloud scale.
    /// </remarks>
    public int RetriesFor(TtsFailureKind kind) => kind switch
    {
        TtsFailureKind.Auth => 0,
        TtsFailureKind.InvalidResponse => 0,
        TtsFailureKind.RateLimited => MaxRetries,
        TtsFailureKind.Server => MaxRetries,
        TtsFailureKind.Timeout => MaxRetries,
        TtsFailureKind.Network => MaxRetries,
        _ => 0,
    };
}