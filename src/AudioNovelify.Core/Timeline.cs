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
        var starts = new List<int>(chunks.Count);
        var cursor = 0;
        for (var i = 0; i < chunks.Count; i++)
        {
            if (i > 0)
            {
                var gap = chunks[i - 1].PauseAfterMs
                    ?? (chunks[i].Speaker == chunks[i - 1].Speaker
                        ? pauseSameSpeakerMs
                        : pauseBetweenSpeakersMs);
                cursor += gap;
            }
            starts.Add(cursor);
            cursor += durationsMs[i];
        }
        return starts;
    }
}
