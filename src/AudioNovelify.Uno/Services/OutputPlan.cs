using AudioNovelify.Core;

namespace AudioNovelify.Uno.Services;

/// <summary>One rendered chunk paired with its source wav path and duration.</summary>
public sealed record RenderedClip(int RowId, string WavPath, int DurationMs, string Text, string? Speaker);

/// <summary>One chunk's scene-cue annotation, if any. Null cue => voice only.</summary>
public sealed record CuedClip(RenderedClip Clip, SoundStage.SceneCue? Cue);

/// <summary>
/// Pure planning helpers for the Result screen's mix and video-export steps.
/// Kept free of UI and NAudio so they can be unit-tested with fake inputs.
/// </summary>
public static class OutputPlan
{
    /// <summary>
    /// 24 kHz 16-bit mono => 48 bytes per millisecond.
    /// </summary>
    public const int BytesPerMsAt24kMono16 = 48; // 24000 Hz * 2 bytes / 1000

    /// <summary>
    /// Computes per-clip durations from wav file sizes. Assumes the render
    /// contract (24 kHz mono 16-bit); a different format yields an estimate.
    /// Missing or unreadable files fall back to <paramref name="defaultMs"/>
    /// so planning never crashes on a partial render.
    /// </summary>
    public static IReadOnlyList<int> ComputeDurationsMs(
        IReadOnlyList<RenderedClip> clips,
        int defaultMs = 1000)
    {
        ArgumentNullException.ThrowIfNull(clips);
        var durations = new List<int>(clips.Count);
        foreach (var clip in clips)
        {
            var ms = defaultMs;
            try
            {
                if (File.Exists(clip.WavPath))
                {
                    var length = new FileInfo(clip.WavPath).Length;
                    if (length > 0)
                        ms = Math.Max(0, (int)(length / BytesPerMsAt24kMono16));
                }
            }
            catch (IOException)
            {
                // Unreadable file: keep the default estimate.
            }
            durations.Add(ms);
        }
        return durations;
    }

    /// <summary>
    /// Builds voice tracks for the mixer from cued clips. Clips with a null
    /// cue are mixed voice-only (never crash); mismatched list lengths fall
    /// back to null cues.
    /// </summary>
    public static IReadOnlyList<SoundStage.VoiceTrack> BuildVoiceTracks(
        IReadOnlyList<RenderedClip> clips,
        IReadOnlyList<SoundStage.SceneCue?>? cues,
        IReadOnlyList<int> durationsMs)
    {
        ArgumentNullException.ThrowIfNull(clips);
        ArgumentNullException.ThrowIfNull(durationsMs);
        if (clips.Count != durationsMs.Count)
            throw new ArgumentException(
                $"Clip count ({clips.Count}) must match duration count ({durationsMs.Count}).",
                nameof(durationsMs));

        var chunks = clips
            .Select(c => new ScriptChunk(
                c.RowId, c.Speaker ?? string.Empty, c.Text,
                Emotion: "neutral", Intensity: 0, Instruct: string.Empty, Status: "done"))
            .ToList();
        var starts = Timeline.ComputeStarts(chunks, durationsMs);

        var tracks = new List<SoundStage.VoiceTrack>(clips.Count);
        for (var i = 0; i < clips.Count; i++)
        {
            var cue = cues is not null && i < cues.Count ? cues[i] : null;
            tracks.Add(new SoundStage.VoiceTrack(clips[i].WavPath, starts[i], cue));
        }
        return tracks;
    }

    /// <summary>
    /// Normalizes a scene-cue list to exactly <paramref name="chunkCount"/>
    /// entries: missing trailing entries become null (voice only). Never
    /// returns null entries beyond the list; never throws on short lists.
    /// </summary>
    public static IReadOnlyList<SoundStage.SceneCue?> PadCues(
        IReadOnlyList<SoundStage.SceneCue?>? cues,
        int chunkCount)
    {
        var result = new List<SoundStage.SceneCue?>(Math.Max(chunkCount, 0));
        if (cues is not null)
            result.AddRange(cues.Take(chunkCount));
        while (result.Count < chunkCount)
            result.Add(null);
        return result;
    }
}