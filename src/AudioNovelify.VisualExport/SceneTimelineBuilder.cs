using System.Globalization;
using System.Text;

namespace AudioNovelify.VisualExport;

/// <summary>One still image and how long it is on screen.</summary>
public sealed record SceneSegment(
    string ImagePath,
    int StartMs,
    int DurationMs,
    string? Speaker,
    string Text);

/// <summary>A scene scene as submitted by the caller, before validation/sorting.</summary>
public sealed record SceneInput(
    string Text,
    string ImagePath,
    int StartMs,
    int DurationMs,
    string? Speaker);

/// <summary>
/// Pure planner: validates scene inputs, sorts by start time, merges consecutive
/// scenes that share the same image, and produces an ffmpeg concat-demuxer file plan.
/// No process launching, no file IO.
/// </summary>
public static class SceneTimelineBuilder
{
    public const int FramesPerSecond = 30;
    /// <summary>Minimum visible duration: one frame at <see cref="FramesPerSecond"/> fps, rounded up to 34ms.</summary>
    public const int MinDurationMs = 34; // ceil(1000 / FramesPerSecond): one frame at 30 fps

    /// <summary>
    /// Validates, sorts by StartMs, and merges consecutive scenes with the same image path
    /// (case-insensitive on Windows). Durations shorter than one frame are raised to
    /// <see cref="MinDurationMs"/>; negative/invalid starts and null paths are rejected.
    /// </summary>
    public static IReadOnlyList<SceneSegment> Build(IEnumerable<SceneInput> scenes)
    {
        ArgumentNullException.ThrowIfNull(scenes);

        var list = new List<SceneSegment>();
        foreach (var s in scenes)
        {
            ArgumentNullException.ThrowIfNull(s);
            if (string.IsNullOrWhiteSpace(s.ImagePath))
                throw new ArgumentException("Scene image path must be non-empty.", nameof(scenes));
            if (string.IsNullOrWhiteSpace(s.Text))
                throw new ArgumentException("Scene text must be non-empty.", nameof(scenes));
            if (s.StartMs < 0)
                throw new ArgumentException($"Scene start ms must be >= 0 (got {s.StartMs}).", nameof(scenes));
            if (s.DurationMs <= 0)
                throw new ArgumentException($"Scene duration must be > 0 (got {s.DurationMs}).", nameof(scenes));

            list.Add(new SceneSegment(
                s.ImagePath,
                s.StartMs,
                Math.Max(MinDurationMs, s.DurationMs),
                s.Speaker,
                s.Text));
        }

        if (list.Count == 0)
            return Array.Empty<SceneSegment>();

        list.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));

        var merged = new List<SceneSegment> { list[0] };
        foreach (var cur in list.Skip(1))
        {
            var last = merged[^1];
            if (PathsEqual(last.ImagePath, cur.ImagePath) && last.StartMs + last.DurationMs == cur.StartMs)
            {
                merged[^1] = new SceneSegment(
                    last.ImagePath,
                    last.StartMs,
                    last.DurationMs + cur.DurationMs,
                    last.Speaker,
                    string.Join('\n', last.Text, cur.Text));
            }
            else
            {
                merged.Add(cur);
            }
        }
        return merged;
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(a.Trim(), b.Trim(),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// Builds the ffmpeg concat-demuxer list file content for the given segments.
    /// Format (one entry per scene):
    /// <code>
    /// file 'path'
    /// duration 3.533
    /// </code>
    /// with the FIRST path repeated as a final bare entry, which is the concat
    /// demuxer's documented requirement for the last duration to take effect.
    /// All paths are emitted as absolute, forward-slashed, single-quoted.
    /// </summary>
    public static string BuildConcatFileContent(IReadOnlyList<SceneSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0)
            throw new ArgumentException("At least one scene segment is required.", nameof(segments));

        var sb = new StringBuilder();
        foreach (var seg in segments)
        {
            sb.Append("file '").Append(NormalizePath(seg.ImagePath)).Append("'\n");
            sb.Append("duration ").Append(Seconds(seg.DurationMs)).Append('\n');
        }
        // Repeat the first entry so the final segment's duration is honored.
        sb.Append("file '").Append(NormalizePath(segments[0].ImagePath)).Append("'\n");
        return sb.ToString();
    }

    /// <summary>Total program length in ms (start-independent): sum of segment durations plus first start.</summary>
    public static int TotalDurationMs(IReadOnlyList<SceneSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0) return 0;
        return segments[0].StartMs + segments.Sum(s => s.DurationMs);
    }

    private static string Seconds(int ms) =>
        (ms / 1000.0).ToString("F3", CultureInfo.InvariantCulture);

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).Replace('\\', '/').Replace("'", "'\\''", StringComparison.Ordinal);
}