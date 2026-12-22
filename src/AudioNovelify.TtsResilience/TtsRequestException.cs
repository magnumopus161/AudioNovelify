using System.Net;
using AudioNovelify.Core;

namespace AudioNovelify.TtsResilience;

/// <summary>
/// Thrown for every TTS request failure that escapes the resilient sender.
/// Carries a <see cref="TtsFailureKind"/> so callers can branch (retry policy,
/// user messaging) without parsing exception text, and the response body
/// fragment (when there was one) for diagnostics.
/// </summary>
public sealed class TtsRequestException : Exception
{
    /// <summary>Stable category of the failure. Never null.</summary>
    public TtsFailureKind Kind { get; }

    /// <summary>
    /// HTTP status code, when the provider actually answered. Null for
    /// timeouts and transport failures that never got a response.
    /// </summary>
    public HttpStatusCode? StatusCode { get; }

    /// <summary>
    /// The chunk that was being rendered, when the failure came from
    /// <see cref="ResilientTtsSender.SendAsync"/> on a ScriptChunk. Null for
    /// voice-design / health-check requests.
    /// </summary>
    public ScriptChunk? Chunk { get; }

    public TtsRequestException(
        TtsFailureKind kind,
        string message,
        HttpStatusCode? statusCode = null,
        ScriptChunk? chunk = null,
        Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        StatusCode = statusCode;
        Chunk = chunk;
    }

    /// <summary>
    /// Maps any exception escaping the HTTP layer onto the taxonomy. A
    /// <see cref="TtsRequestException"/> from a nested layer passes through
    /// untouched so the original kind survives rethrows.
    /// </summary>
    internal static TtsRequestException Classify(Exception ex, string context, ScriptChunk? chunk = null)
    {
        if (ex is TtsRequestException known)
            return known;

        if (ex is OperationCanceledException)
            return new TtsRequestException(TtsFailureKind.Timeout, $"{context} timed out.", null, chunk, ex);

        if (ex is HttpRequestException httpEx)
            return new TtsRequestException(TtsFailureKind.Network, $"{context}: {httpEx.Message}", null, chunk, httpEx);

        return new TtsRequestException(TtsFailureKind.InvalidResponse, $"{context}: {ex.Message}", null, chunk, ex);
    }
}