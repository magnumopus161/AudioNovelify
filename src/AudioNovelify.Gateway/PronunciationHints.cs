using AudioNovelify.Core;

namespace AudioNovelify.Gateway;

/// <summary>
/// Additive pronunciation-hint seam for the TTS render path. TtsOptions is a frozen
/// record consumed by five sibling threads, so the hint channel is NOT added there;
/// callers pass a dictionary + language straight into the gateway's SpeakAsync overload
/// (or pre-apply via <see cref="PronunciationTextPreprocessor"/> upstream).
///
/// Provider markup status: TtsGateway currently has no phoneme/SSML/text-transform
/// seam — text goes out as chunk.Text for every provider kind. Therefore the hint is
/// applied as plain text replacement (documented follow-up: ElevenLabs alias
/// spellings / SSML on the v3 lane, instruct-text wrapping for OpenAI-compatible).
/// </summary>
public static class PronunciationHints
{
    /// <summary>
    /// Applies the dictionary to the chunk's text. Returns the ORIGINAL chunk instance
    /// when the dictionary is null/empty or nothing matched (zero-cost path: no new
    /// allocation, no change to chunk identity so seed hints and QA hashes stay stable).
    /// Otherwise returns a clone of the chunk with <see cref="ScriptChunk.Text"/>
    /// replaced; Emotion/Instruct/other fields carry over unchanged.
    /// </summary>
    public static ScriptChunk ApplyToChunk(
        ScriptChunk chunk,
        PronunciationDictionary? dictionary,
        PronunciationMarkup markup = PronunciationMarkup.Plain)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        var processed = PronunciationTextPreprocessor.Apply(chunk.Text, dictionary, markup);
        if (ReferenceEquals(processed, chunk.Text))
            return chunk;
        return chunk with { Text = processed };
    }

    /// <summary>
    /// Whether the current provider lane has a dedicated phoneme/markup channel.
    /// False for every kind today (no seam exists in TtsGateway); kept as an explicit
    /// decision point so wiring can branch once provider markup lands.
    /// </summary>
    public static bool ProviderSupportsMarkup(TtsProviderKind provider) => false;
}