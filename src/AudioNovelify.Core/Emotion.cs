namespace AudioNovelify.Core;

public static class Emotion
{
    public static readonly IReadOnlyList<string> All = new[]
    {
        "neutral", "happy", "sad", "angry", "fear", "surprise",
        "disgust", "shame", "hope", "tense", "tender", "mocking",
    };

    public static bool IsValid(string? value) =>
        !string.IsNullOrEmpty(value) && All.Contains(value);
}
