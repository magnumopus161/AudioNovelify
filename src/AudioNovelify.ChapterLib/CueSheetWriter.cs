using System.Globalization;
using System.Text;

namespace AudioNovelify.ChapterLib;

/// <summary>
/// Pure .cue sheet emitter for Audacity / CD-image workflows. One track per chapter:
/// INDEX 00 is the track offset within the file, INDEX 01 the actual audio start
/// (identical here since chapter audio begins immediately). Timestamps are the cue
/// convention MM:SS:FF with FF = frames at the given <paramref name="framesPerSecond"/>
/// (75 always; 44.1 kHz audio is standard). Pure string function; no IO, no culture
/// surprises (invariant formatting, CRLF line endings per the cue convention).
/// </summary>
public static class CueSheetWriter
{
    /// <summary>Fixed frame count per second in cue timestamps.</summary>
    public const int FramesPerSecond = 75;

    /// <summary>
    /// Builds the cue sheet text for <paramref name="chapters"/> over
    /// <paramref name="fileName"/>. Chapters are sorted by start time; tracks are
    /// numbered 01..N. Titles exceeding the format's practical width are not truncated
    /// (the cue spec is unbounded; consumers clip).
    /// </summary>
    public static string Build(string fileName, IReadOnlyList<ChapterMarker> chapters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(chapters);
        if (chapters.Count == 0)
            throw new ArgumentException("At least one chapter is required.", nameof(chapters));

        var ordered = chapters
            .Select((c, i) => (c, i))
            .OrderBy(x => x.c.StartMs)
            .ThenBy(x => x.i)
            .ToList();

        var sb = new StringBuilder();
        for (var i = 0; i < ordered.Count; i++)
        {
            var track = (i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(2, '0');
            sb.Append("TRACK ").Append(track).Append(" AUDIO\r\n");
            sb.Append("TITLE \"").Append(Escape(ordered[i].c.Title)).Append("\"\r\n");

            var index00 = FormatTimestamp(ordered[i].c.StartMs);
            sb.Append("  INDEX 00 ").Append(index00).Append("\r\n");
            sb.Append("  INDEX 01 ").Append(index00).Append("\r\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Formats milliseconds as cue MM:SS:FF (75 frames/second, minutes unbounded).
    /// Sub-frame remainders are floored, never rounded up (a rounded-up frame past
    /// the chapter start would be invalid).
    /// </summary>
    public static string FormatTimestamp(long startMs)
    {
        if (startMs < 0)
            throw new ArgumentOutOfRangeException(nameof(startMs), "Start must be non-negative.");

        long totalFrames = (startMs * FramesPerSecond) / 1000;
        long frames = totalFrames % FramesPerSecond;
        long totalSeconds = totalFrames / FramesPerSecond;
        long seconds = totalSeconds % 60;
        long minutes = totalSeconds / 60;

        return string.Create(CultureInfo.InvariantCulture,
            $"{minutes}:{seconds:D2}:{frames:D2}");
    }

    /// <summary>Strips quotes and control characters that would break the quoted title.</summary>
    private static string Escape(string title) =>
        title.Replace("\"", string.Empty, StringComparison.Ordinal)
             .Replace("\r", string.Empty, StringComparison.Ordinal)
             .Replace("\n", string.Empty, StringComparison.Ordinal);
}