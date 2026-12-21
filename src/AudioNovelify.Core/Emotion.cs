namespace AudioNovelify.Core;

public static class Emotion
{
    public static readonly IReadOnlyList<string> All = new[]
    {
        "neutral", "happy", "sad", "angry", "fear", "surprise",
        "disgust", "shame", "hope", "tense", "tender", "mocking",
    };

    public static bool IsValid(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && All.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns the lowercase canonical form of a valid emotion,
    /// or null when the value is not part of the taxonomy.
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (!IsValid(value))
            return null;
        return value!.Trim().ToLowerInvariant();
    }
}