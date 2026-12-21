using AudioNovelify.Core;

namespace AudioNovelify.Uno.Services;

/// <summary>
/// Pure planning for SRT subtitle export from rendered chunks (M2).
/// Kept free of UI and NAudio so it can be unit-tested with fake inputs,
/// same pattern as <see cref="OutputPlan"/>.
/// </summary>
public static class SrtExportPlanner
{
    /// <summary>
    /// Builds cues from timeline starts and ends: <see cref="Timeline.ComputeStarts"/>
    /// over the chunk texts and durations, end = start + duration. Empty or
    /// whitespace-only cue text is dropped (matches SrtWriter's silent-cue rule);
    /// a cue with no text never occupies timeline space here.
    /// </summary>
    public static IReadOnlyList<SrtCue> PlanCues(
        IReadOnlyList<ScriptChunk> chunks,
        IReadOnlyList<int> durationsMs,
        int pauseBetweenSpeakersMs = Timeline.PauseBetweenSpeakersMs,
        int pauseSameSpeakerMs = Timeline.PauseSameSpeakerMs)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(durationsMs);

        if (chunks.Count != durationsMs.Count)
            throw new ArgumentException(
                $"Chunk count ({chunks.Count}) must match duration count ({durationsMs.Count}).",
                nameof(durationsMs));

        var starts = Timeline.ComputeStarts(chunks, durationsMs, pauseBetweenSpeakersMs, pauseSameSpeakerMs);
        var cues = new List<SrtCue>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(chunks[i].Text))
                continue; // nothing to show for this chunk

            var start = starts[i];
            var duration = Math.Max(0, durationsMs[i]);
            cues.Add(new SrtCue(start, start + duration, chunks[i].Text, chunks[i].Speaker));
        }
        return cues;
    }

    /// <summary>
    /// Renders the SRT sidecar text from measured/predicted durations.
    /// Timing rules match the merge path (same <see cref="OutputPlan"/> duration
    /// estimate and Timeline gap rules), so cues stay in sync with the audio.
    /// </summary>
    public static string BuildSrt(
        IReadOnlyList<ScriptChunk> chunks,
        IReadOnlyList<int> durationsMs,
        bool includeSpeakerLabels = true)
    {
        var cues = PlanCues(chunks, durationsMs);
        return SrtWriter.Write(cues, includeSpeakerLabels);
    }
}