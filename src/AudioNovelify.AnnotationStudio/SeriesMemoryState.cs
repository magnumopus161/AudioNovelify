using System.Text.Json;

namespace AudioNovelify.AnnotationStudio;

/// <summary>
/// Serializable snapshot of <see cref="SceneSummaryAccumulator"/> state for series
/// memory (M3). Persistence and restore live here (pure, no I/O) so the accumulator
/// can be handed across projects/volumes without Infrastructure needing its own copy
/// of the format.
/// </summary>
public sealed record SeriesMemoryState(
    int SceneCount,
    IReadOnlyList<string> Scenes,
    IReadOnlyList<string> KnownCharacters);

/// <summary>
/// Pure serialize/restore for series memory snapshots. Round-trips
/// <see cref="SeriesMemoryState"/> to/from stable JSON (System.Text.Json).
/// </summary>
public static class SeriesMemorySerializer
{
    public static SeriesMemoryState Capture(SceneSummaryAccumulator accumulator)
    {
        ArgumentNullException.ThrowIfNull(accumulator);
        return new SeriesMemoryState(
            accumulator.SceneCount,
            accumulator.StoryScenes.ToList(),
            accumulator.KnownCharacters.ToList());
    }

    public static string ToJson(SeriesMemoryState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return JsonSerializer.Serialize(state);
    }

    /// <summary>
    /// Deserializes a stored snapshot. Returns an empty state for null/blank input;
    /// malformed JSON throws <see cref="JsonException"/> (callers persist snapshots
    /// themselves, so corruption is a real error worth surfacing).
    /// </summary>
    public static SeriesMemoryState FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new SeriesMemoryState(0, [], []);

        var state = JsonSerializer.Deserialize<SeriesMemoryState>(json)
            ?? throw new JsonException("Series memory snapshot deserialized to null.");
        return state with
        {
            Scenes = state.Scenes ?? [],
            KnownCharacters = state.KnownCharacters ?? [],
        };
    }

    /// <summary>
    /// Restores an accumulator from a stored snapshot: the exact scene list and known
    /// characters are reinstalled, so the sliding window continues exactly where the
    /// saved volume left off.
    /// </summary>
    public static void Restore(SceneSummaryAccumulator accumulator, SeriesMemoryState state)
    {
        ArgumentNullException.ThrowIfNull(accumulator);
        ArgumentNullException.ThrowIfNull(state);
        accumulator.RestoreFrom(state.Scenes, state.KnownCharacters);
    }
}