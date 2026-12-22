using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using AudioNovelify.SoundStage;

namespace AudioNovelify.TimelinePreview;

/// <summary>
/// One script row plus its resolved wav path, duration hint and cue, ready
/// for preview timeline assembly. Pure input data; no UI, no file IO.
/// </summary>
/// <param name="Row">The source script row (id, speaker, text, pause override).</param>
/// <param name="WavPath">Path of the rendered chunk wav, if one exists.</param>
/// <param name="DurationHintMs">
/// Fallback duration when the wav is missing or unreadable (e.g. from a
/// previous render's size-based estimate). Negative values are clamped.
/// </param>
/// <param name="CueMood">Scene-cue mood name (SceneMood enum value, case-insensitive); null/unknown = voice only.</param>
/// <param name="HasImage">Whether a scene image resolves for this chunk.</param>
public sealed record TimelinePreviewInput(
    ScriptRow Row,
    string? WavPath,
    int? DurationHintMs = null,
    string? CueMood = null,
    bool HasImage = false);

/// <summary>
/// Builds the ordered, merged <see cref="PreviewScene"/> list behind the
/// scene timeline strip. Pure planning: durations come from wav files when
/// readable (NAudio) and from hints otherwise; positioning reuses
/// <see cref="Timeline.ComputeStarts"/> so the strip matches the mixer and
/// video export by construction. Consecutive chunks with the same speaker
/// AND mood are merged into one segment (gaps included in the duration).
/// Never throws on empty input, zero durations or missing wavs.
/// </summary>
public static class TimelinePreviewBuilder
{
    /// <summary>QA flag codes emitted on merged segments (stable, testable strings).</summary>
    public const string FlagMissingAudio = "missing-audio";
    public const string FlagMissingImage = "missing-image";
    public const string FlagMissingText = "missing-text";
    public const string FlagZeroDuration = "zero-duration";

    /// <summary>
    /// Builds preview scenes from script rows. Rows are sorted by Id before
    /// layout (defensive: input order is not trusted), zero durations are
    /// allowed, missing/unreadable wavs fall back to <c>DurationHintMs</c>.
    /// </summary>
    public static IReadOnlyList<PreviewScene> Build(
        IEnumerable<TimelinePreviewInput> inputs,
        Func<string, int>? durationResolver = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        durationResolver ??= ResolveWavDurationMs;

        var sorted = inputs.OrderBy(i => i.Row?.Id ?? int.MaxValue).ToList();
        if (sorted.Count == 0)
            return [];

        var chunks = new List<ScriptChunk>(sorted.Count);
        var durationsMs = new List<int>(sorted.Count);
        var hasAudio = new List<bool>(sorted.Count);
        var perChunkFlags = new List<List<string>>(sorted.Count);

        for (var i = 0; i < sorted.Count; i++)
        {
            var input = sorted[i];
            var row = input.Row ?? throw new ArgumentException(
                $"TimelinePreviewInput[{i}] has a null Row.", nameof(inputs));
            var speaker = row.Speaker ?? string.Empty;
            var flags = new List<string>();

            var duration = 0;
            if (!string.IsNullOrWhiteSpace(input.WavPath))
            {
                duration = durationResolver(input.WavPath!);
                hasAudio.Add(duration > 0);
                if (duration <= 0)
                    flags.Add(FlagMissingAudio);
            }
            else
            {
                hasAudio.Add(false);
                flags.Add(FlagMissingAudio);
            }

            if (duration <= 0)
            {
                // Fall back to the hint (size-based estimate from a prior pass).
                duration = Math.Max(0, input.DurationHintMs ?? 0);
                if (duration <= 0)
                    flags.Add(FlagZeroDuration);
            }

            if (!input.HasImage)
                flags.Add(FlagMissingImage);
            if (string.IsNullOrWhiteSpace(row.Text))
                flags.Add(FlagMissingText);

            chunks.Add(new ScriptChunk(
                row.Id, speaker, row.Text ?? string.Empty,
                row.Emotion ?? "neutral", row.Intensity, row.Instruct ?? string.Empty,
                "done", row.PauseAfterMs));
            durationsMs.Add(Math.Max(0, duration));
            perChunkFlags.Add(flags);
        }

        var starts = Timeline.ComputeStarts(chunks, durationsMs);

        // Merge consecutive chunks with the same speaker AND mood; a gap
        // between merged chunks stays inside the merged duration (start of
        // the next chunk minus start of the run), which is exactly what the
        // strip shows.
        var scenes = new List<PreviewScene>();
        var runStartMs = 0;
        var runStartIdx = 0;
        for (var i = 1; i <= sorted.Count; i++)
        {
            var continueRun = i < sorted.Count &&
                SameSpeaker(chunks[i - 1].Speaker, chunks[i].Speaker) &&
                MoodOf(sorted[i - 1].CueMood) == MoodOf(sorted[i].CueMood);
            if (continueRun)
                continue;

            var runDuration = starts[i - 1] + durationsMs[i - 1] - runStartMs;
            var flags = new List<string>();
            var imageAll = true;
            var audioAll = true;
            var ids = new List<int>(i - runStartIdx);
            var speaker = chunks[runStartIdx].Speaker;
            // Per-chunk flags already include missing-image/audio for every
            // uncovered chunk in the run, so the run-level flags follow.
            for (var j = runStartIdx; j < i; j++)
            {
                ids.Add(sorted[j].Row!.Id);
                imageAll &= sorted[j].HasImage;
                audioAll &= hasAudio[j];
                foreach (var f in perChunkFlags[j])
                    if (!flags.Contains(f))
                        flags.Add(f);
            }

            scenes.Add(new PreviewScene(
                Index: scenes.Count,
                StartMs: Math.Max(0, runStartMs),
                DurationMs: Math.Max(0, runDuration),
                Speaker: speaker,
                Mood: MoodOf(sorted[runStartIdx].CueMood),
                HasImage: imageAll,
                HasAudio: audioAll,
                QaFlags: flags,
                ChunkIds: ids));

            if (i == sorted.Count)
                break; // run closed; nothing left to re-seed

            runStartMs = starts[i];
            runStartIdx = i;
        }

        return scenes;
    }

    /// <summary>
    /// Measures a wav file's duration in ms via NAudio. Returns 0 when the
    /// file is missing, unreadable or has no data. Never throws.
    /// </summary>
    public static int ResolveWavDurationMs(string wavPath)
    {
        if (string.IsNullOrWhiteSpace(wavPath))
            return 0;
        try
        {
            if (!File.Exists(wavPath))
                return 0;
            using var reader = new NAudio.Wave.AudioFileReader(wavPath);
            var ms = (int)Math.Round(reader.TotalTime.TotalMilliseconds);
            return Math.Max(0, ms);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or InvalidDataException or EndOfStreamException
            or FormatException)
        {
            return 0;
        }
    }

    private static bool SameSpeaker(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static SoundStage.SceneMood MoodOf(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        System.Enum.TryParse<SoundStage.SceneMood>(name, ignoreCase: true, out var mood)
            ? mood
            : SoundStage.SceneMood.None;

}
