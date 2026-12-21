namespace AudioNovelify.Core;

public static class Timeline
{
    public const int PauseBetweenSpeakersMs = 500;
    public const int PauseSameSpeakerMs = 250;

    public static IReadOnlyList<int> ComputeStarts(
        IReadOnlyList<ScriptChunk> chunks,
        IReadOnlyList<int> durationsMs,
        int pauseBetweenSpeakersMs = PauseBetweenSpeakersMs,
        int pauseSameSpeakerMs = PauseSameSpeakerMs)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(durationsMs);

        if (chunks.Count != durationsMs.Count)
            throw new ArgumentException(
                $"Chunk count ({chunks.Count}) must match duration count ({durationsMs.Count}).",
                nameof(durationsMs));

        var starts = new List<int>(chunks.Count);
        var cursor = 0;
        for (var i = 0; i < chunks.Count; i++)
        {
            if (i > 0)
            {
                var gap = chunks[i - 1].PauseAfterMs
                    ?? (string.Equals(chunks[i].Speaker, chunks[i - 1].Speaker, StringComparison.OrdinalIgnoreCase)
                        ? pauseSameSpeakerMs
                        : pauseBetweenSpeakersMs);
                if (gap < 0)
                    gap = 0;
                cursor += gap;
            }
            starts.Add(cursor);
            cursor += Math.Max(0, durationsMs[i]);
        }
        return starts;
    }
}