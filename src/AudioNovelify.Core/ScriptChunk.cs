namespace AudioNovelify.Core;

public sealed record ScriptChunk(
    int Id,
    string Speaker,
    string Text,
    string Emotion,
    double Intensity,
    string Instruct,
    string Status,
    int? PauseAfterMs = null,
    /// <summary>
    /// BCP-47 language tag of this chunk's text (M3 i18n). Null = project default language;
    /// set by the translation stage when a chunk's language differs from the default.
    /// </summary>
    string? Lang = null,
    /// <summary>
    /// Id of the source chunk this chunk was translated from (M3 i18n). Null = original.
    /// </summary>
    int? TranslationOf = null);
