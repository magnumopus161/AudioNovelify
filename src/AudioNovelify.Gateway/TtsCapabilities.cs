namespace AudioNovelify.Gateway;

/// <summary>What the configured speech backend can do beyond reading text with a named voice.</summary>
public static class TtsCapabilities
{
    /// <summary>
    /// Whether a character's reference WAV shapes the rendered voice, which is also what makes
    /// designing one from a description worthwhile. ElevenLabs and plain OpenAI-compatible
    /// endpoints ignore the file.
    /// </summary>
    public static bool UsesReferenceAudio(string? provider, string? model) =>
        TtsProviderSettings.ParseProvider(provider) switch
        {
            TtsProviderKind.OpenAiCompatible => IsQwen3Tts(model),
            TtsProviderKind.ElevenLabs => false,
            _ => true,
        };

    /// <summary>The server in <c>deploy/qwen3tts_modal.py</c>, which accepts reference audio and designs voices.</summary>
    public static bool IsQwen3Tts(string? model) =>
        model?.Trim().StartsWith("qwen3-tts", StringComparison.OrdinalIgnoreCase) == true;
}
