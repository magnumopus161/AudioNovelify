namespace AudioNovelify.AnnotationStudio;

/// <summary>
/// Rolling cross-section state for the sliding-window annotation loop:
/// the previous scene's summary, a condensed story-so-far narrative, and the
/// union of character names seen so far (used to keep speaker names stable).
/// Pure and deterministic; no LLM calls.
/// </summary>
public sealed class SceneSummaryAccumulator
{
    /// <summary>Maximum characters kept for the previous-scene summary window.</summary>
    public const int MaxPreviousSummaryChars = 800;

    /// <summary>Maximum characters kept for the rolling story-so-far block.</summary>
    public const int MaxStorySoFarChars = 1600;

    private readonly List<string> _storyScenes = new();
    private readonly HashSet<string> _characters = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Default constructor for fresh accumulators.</summary>
    public SceneSummaryAccumulator()
    {
    }

    /// <summary>
    /// Copy constructor for series-memory restore (M3): seeds a new accumulator with the
    /// scene list and character set of an existing one. Used by
    /// <see cref="SeriesMemorySerializer.Restore"/> after replaying snapshots.
    /// </summary>
    public SceneSummaryAccumulator(SceneSummaryAccumulator other)
    {
        ArgumentNullException.ThrowIfNull(other);
        _storyScenes.AddRange(other._storyScenes);
        foreach (var name in other._characters)
            _characters.Add(name);
        PreviousSceneSummary = other.PreviousSceneSummary;
        SceneCount = other.SceneCount;
    }

    /// <summary>Summary of the most recently annotated scene (feeds the next prompt).</summary>
    public string? PreviousSceneSummary { get; private set; }

    /// <summary>All character names observed across scenes.</summary>
    public IReadOnlySet<string> KnownCharacters => _characters;

    /// <summary>
    /// The condensed per-scene summary lines feeding <see cref="StorySoFar"/>
    /// ("Scene N: ..."), oldest first. Exposed so series memory (M3) can persist and
    /// restore the exact scene list, not just the truncated rolling narrative.
    /// </summary>
    public IReadOnlyList<string> StoryScenes => _storyScenes;

    /// <summary>Number of scenes absorbed so far.</summary>
    public int SceneCount { get; private set; }

    /// <summary>
    /// The rolling story-so-far narrative: recent scenes joined, capped at
    /// <see cref="MaxStorySoFarChars"/> by dropping the oldest scenes first.
    /// </summary>
    public string StorySoFar => string.Join("\n", _storyScenes);

    /// <summary>
    /// Absorbs one scene's annotation output. If the model omitted its summary,
    /// a fallback is synthesized from the first and last sentences of the scene
    /// text so the sliding window never breaks.
    /// </summary>
    public void Absorb(SceneAnnotation annotation, string? sceneTextFallback = null)
    {
        ArgumentNullException.ThrowIfNull(annotation);

        var summary = annotation.Summary?.Trim();
        if (string.IsNullOrEmpty(summary))
            summary = SynthesizeSummary(sceneTextFallback ?? annotation.Chunks.Select(c => c.Text).FirstOrDefault() ?? "");

        summary = Truncate(summary, MaxPreviousSummaryChars);

        PreviousSceneSummary = summary;
        _storyScenes.Add($"Scene {SceneCount + 1}: {summary}");
        SceneCount++;

        if (annotation.Scene is { } scene)
        {
            foreach (var name in scene.Characters)
            {
                if (!string.IsNullOrWhiteSpace(name))
                    _characters.Add(name.Trim());
            }
        }

        // Keep the rolling narrative bounded: drop oldest scenes until it fits.
        var joined = StorySoFar;
        while (joined.Length > MaxStorySoFarChars && _storyScenes.Count > 1)
        {
            _storyScenes.RemoveAt(0);
            joined = StorySoFar;
        }
    }

    /// <summary>Adds names the annotator should reuse, e.g. the cast a project already has.</summary>
    public void AddCharacters(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        foreach (var name in names)
        {
            // NARRATOR is not a character the model needs to be told about.
            if (!string.IsNullOrWhiteSpace(name) && !name.Trim().Equals("NARRATOR", StringComparison.OrdinalIgnoreCase))
                _characters.Add(name.Trim());
        }
    }

    /// <summary>Resets all state (e.g. when re-annotating a book from scratch).</summary>
    public void Reset()
    {
        PreviousSceneSummary = null;
        _storyScenes.Clear();
        _characters.Clear();
        SceneCount = 0;
    }

    /// <summary>
    /// Installs a previously captured scene list and character set verbatim
    /// (series-memory restore, M3): resets first, then reinstalls the exact stored
    /// lines and names without re-running the sliding-window trimming, so a restored
    /// accumulator matches the saved one scene-for-scene.
    /// </summary>
    public void RestoreFrom(IEnumerable<string> sceneLines, IEnumerable<string> characters)
    {
        ArgumentNullException.ThrowIfNull(sceneLines);
        ArgumentNullException.ThrowIfNull(characters);

        Reset();
        foreach (var line in sceneLines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            _storyScenes.Add(line);
        }

        foreach (var name in characters)
        {
            if (!string.IsNullOrWhiteSpace(name))
                _characters.Add(name.Trim());
        }

        SceneCount = _storyScenes.Count;
        PreviousSceneSummary = _storyScenes.Count > 0
            ? StripScenePrefix(_storyScenes[^1])
            : null;
    }

    /// <summary>
    /// Removes the <c>"Scene N: "</c> prefix produced by <see cref="Absorb"/> so a
    /// restored <see cref="PreviousSceneSummary"/> matches the raw summary that was
    /// originally absorbed.
    /// </summary>
    private static string StripScenePrefix(string line)
    {
        if (!line.StartsWith("Scene ", StringComparison.Ordinal))
            return line;

        var colon = line.IndexOf(':');
        if (colon > "Scene ".Length &&
            int.TryParse(line.AsSpan("Scene ".Length, colon - "Scene ".Length), out _))
        {
            return line[(colon + 1)..].TrimStart();
        }

        return line;
    }

    /// <summary>
    /// Builds a minimal summary from raw text when the model's summary is missing:
    /// the first sentence plus an ellipsis if there is more.
    /// </summary>
    internal static string SynthesizeSummary(string text)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
            return "(no scene text)";

        var terminators = new[] { '.', '!', '?', '。', '！', '？', '\n' };
        for (var i = 0; i < Math.Min(trimmed.Length, 200); i++)
        {
            if (Array.IndexOf(terminators, trimmed[i]) >= 0)
            {
                var sentence = trimmed[..(i + 1)].Trim();
                return i + 1 < trimmed.Length ? sentence + " ..." : sentence;
            }
        }

        return Truncate(trimmed, 200);
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..(max - 3)] + "...";
}