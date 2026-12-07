namespace AudioNovelify.Gateway;

public enum TtsProviderKind
{
    LocalSidecar,
    OpenAiCompatible,
    ElevenLabs,
}

public sealed record TtsProviderSettings(
    TtsProviderKind Provider,
    string BaseUrl,
    string ApiKey,
    string Model,
    string DefaultVoice)
{
    public static TtsProviderKind ParseProvider(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "elevenlabs" => TtsProviderKind.ElevenLabs,
            "local" or "sidecar" => TtsProviderKind.LocalSidecar,
            _ => TtsProviderKind.OpenAiCompatible,
        };

    public static string DefaultBaseUrl(TtsProviderKind provider) => provider switch
    {
        TtsProviderKind.ElevenLabs => "https://api.elevenlabs.io/v1",
        TtsProviderKind.LocalSidecar => "http://127.0.0.1:4200",
        _ => "https://api.openai.com/v1",
    };

    public static string DefaultModel(TtsProviderKind provider) => provider switch
    {
        TtsProviderKind.ElevenLabs => "eleven_multilingual_v2",
        TtsProviderKind.LocalSidecar => "",
        _ => "gpt-4o-mini-tts",
    };

    public static string DefaultVoiceFor(TtsProviderKind provider) => provider switch
    {
        TtsProviderKind.ElevenLabs => "21m00Tcm4TlvDq8ikWAM",
        TtsProviderKind.LocalSidecar => "Ryan",
        _ => "coral",
    };
}
