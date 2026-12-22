namespace AudioNovelify.TtsResilience;

/// <summary>
/// Stable error taxonomy for TTS request failures so callers can branch
/// without string-matching exception messages (e.g. never retry <see cref="Auth"/>).
/// </summary>
public enum TtsFailureKind
{
    /// <summary>Unconfigured or rejected credentials (missing key, 401, 403).</summary>
    Auth = 0,

    /// <summary>Server asked us to slow down (429) or is overloaded (5xx).</summary>
    RateLimited = 1,

    /// <summary>Transient server-side failure (5xx other than 429, e.g. 500/502/503).</summary>
    Server = 2,

    /// <summary>The request did not complete within the per-request timeout.</summary>
    Timeout = 3,

    /// <summary>The provider answered 2xx but the payload was unusable.</summary>
    InvalidResponse = 4,

    /// <summary>Transport-level failure (DNS, connection refused/reset, etc.).</summary>
    Network = 5,
}