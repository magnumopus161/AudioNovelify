namespace AudioNovelify.AnnotationStudio;

/// <summary>
/// Typed scene cue extracted from an annotation response, intended as the input
/// contract for the future SoundStage feature (ambience beds, mood music,
/// scene-location art). ASSUMPTION: SoundStage will define its own cue record;
/// this shape is expected to match its scene-level inputs 1:1 — see
/// integration-notes.md for the field mapping and the open questions.
/// </summary>
public sealed record SceneCue(
    int SectionIndex,
    string Mood,
    string Ambience,
    string Location,
    IReadOnlyList<string> Characters,
    string? ImagePromptHint);

/// <summary>
/// Maps the <c>scene</c> object of a parsed <see cref="SceneAnnotation"/> into a
/// typed <see cref="SceneCue"/>. Null when the annotation carried no scene block.
/// </summary>
public static class SceneCueInference
{
    public static SceneCue? FromAnnotation(SceneAnnotation annotation)
    {
        ArgumentNullException.ThrowIfNull(annotation);
        if (annotation.Scene is not { } scene)
            return null;

        return new SceneCue(
            annotation.SectionIndex,
            scene.Mood ?? "",
            scene.Ambience ?? "",
            scene.Location ?? "",
            scene.Characters ?? [],
            scene.ImagePromptHint);
    }

    /// <summary>
    /// Convenience overload accepting the raw JSON metadata object shape directly
    /// ({ "mood": ..., "ambience": ..., ... }), for callers that parse JSON
    /// without going through <see cref="AnnotationPromptBuilder"/>.
    /// </summary>
    public static SceneCue? FromJson(
        int sectionIndex,
        string? mood,
        string? ambience,
        string? location,
        IReadOnlyList<string>? characters,
        string? imagePromptHint) =>
        new(
            sectionIndex,
            mood ?? "",
            ambience ?? "",
            location ?? "",
            characters ?? [],
            imagePromptHint);
}