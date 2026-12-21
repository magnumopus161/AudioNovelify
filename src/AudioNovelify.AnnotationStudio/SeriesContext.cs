namespace AudioNovelify.AnnotationStudio;

/// <summary>
/// Cross-volume context folded into the annotation prompt for a project that belongs
/// to a series (M3 series memory): the accumulated story so far, the cast known from
/// previous volumes (used to keep speaker names stable), and a per-character
/// pronunciation dictionary (canonical name -&gt; spoken form hint).
/// Immutable snapshot; producers construct it once per annotation run.
/// </summary>
public sealed record SeriesContext(
    string? StorySoFar,
    IReadOnlySet<string>? KnownCharacters,
    IReadOnlyDictionary<string, string>? Pronunciations);