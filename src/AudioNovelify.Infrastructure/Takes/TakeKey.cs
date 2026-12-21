using AudioNovelify.CostStudio;

namespace AudioNovelify.Infrastructure.Takes;

/// <summary>
/// The two hashes that key a take (roadmap M1, cross-cutting decision 5): takes are
/// keyed by CONTENT hash, never by chunk Id, so re-annotating a project can never
/// silently misattach an old take to different text.
/// </summary>
/// <param name="ChunkHash">
/// ContentKeyHasher hash over the chunk's text + speaker + emotion + voice/render parameters.
/// Two renders of identical content hash identically; any change to any component changes it.
/// </param>
/// <param name="VoiceParamsHash">
/// ContentKeyHasher hash over the render parameters ONLY. Takes saved with the same
/// (ChunkHash, VoiceParamsHash) are one A/B family; switching active takes only ever
/// happens inside a family.
/// </param>
public sealed record TakeKey(string ChunkHash, string VoiceParamsHash);

/// <summary>
/// Canonical take-key derivation: text + speaker + emotion + render parameters
/// (provider, voice, reference wav, intensity, seed, take seed, language) hashed
/// through the CostStudio content-key contract. Mirrors the render path's chunk
/// content key so a take saved here matches the cache key the renderer computed.
/// </summary>
public static class TakeKeyBuilder
{
    /// <summary>
    /// Builds the (chunk, voice-params) hash pair for one rendered chunk.
    /// </summary>
    /// <param name="text">Exact chunk text as rendered.</param>
    /// <param name="speaker">Resolved speaker name (as stored on the script row).</param>
    /// <param name="emotion">Emotion label driving prosody.</param>
    /// <param name="parameters">
    /// All render parameters that change the audio (provider, voice, reference wav,
    /// intensity, seed, take seed, language...). Serialized sorted, so dictionary
    /// order cannot shift the hash.
    /// </param>
    public static TakeKey Build(string text, string speaker, string emotion, IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var chunkHash = ContentKeyHasher.ComputeHash(
            new ContentKeySpec(text, speaker, emotion, parameters));
        var voiceParamsHash = ContentKeyHasher.ComputeHash(
            new ContentKeySpec(string.Empty, string.Empty, string.Empty, parameters));
        return new TakeKey(chunkHash, voiceParamsHash);
    }
}