namespace AudioNovelify.Core;

public sealed record ScriptChunk(
    int Id,
    string Speaker,
    string Text,
    string Emotion,
    double Intensity,
    string Instruct,
    string Status,
    int? PauseAfterMs = null);
