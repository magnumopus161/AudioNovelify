using System.Globalization;
using System.Text;

namespace AudioNovelify.ChapterLib;

/// <summary>Book-level metadata tags written into the FFMETADATA sidecar.</summary>
/// <param name="Title">iPod-style <c>title</c> tag (book title).</param>
/// <param name="Artist">Typically the narrator.</param>
/// <param name="Album">Typically the series/book name.</param>
/// <param name="Date">Release year, e.g. "2026"; optional.</param>
/// <param name="Genre">e.g. "Audiobook"; optional.</param>
/// <param name="Comment">Optional comment.</param>
public sealed record AudiobookMetadata(
    string Title,
    string? Artist = null,
    string? Album = null,
    string? Date = null,
    string? Genre = null,
    string? Comment = null);

/// <summary>
/// Pure FFMETADATA1 sidecar writer, following the same chapter-block convention as
/// Infrastructure's <c>AudiobookExporter</c> (TIMEBASE=1/1000, END from the next
/// chapter's start, last chapter clamped to the total duration) but standalone: no
/// FFMpegCore, no process launching, and it also emits the book-level tag lines.
/// </summary>
public static class FfmpegMetadataWriter
{
    /// <summary>
    /// Builds the full FFMETADATA1 content: header, book tags, then one [CHAPTER]
    /// block per marker. Markers are sorted by start time; END is the next chapter's
    /// start (clamped so END &gt;= START) and the last chapter's END is
    /// <paramref name="totalDurationMs"/>.
    /// </summary>
    public static string Build(
        AudiobookMetadata metadata,
        IReadOnlyList<ChapterMarker> chapters,
        long totalDurationMs)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(chapters);
        if (totalDurationMs < 0)
            throw new ArgumentOutOfRangeException(nameof(totalDurationMs), "Total duration must be non-negative.");
        if (chapters.Count == 0)
            throw new ArgumentException("At least one chapter marker is required.", nameof(chapters));
        if (string.IsNullOrWhiteSpace(metadata.Title))
            throw new ArgumentException("Book title is required.", nameof(metadata));

        var ordered = chapters
            .Select((c, i) => (c, i))
            .OrderBy(x => x.c.StartMs)
            .ThenBy(x => x.i)
            .ToList();

        var sb = new StringBuilder();
        sb.Append(";FFMETADATA1").Append('\n');

        AppendTag(sb, "title", metadata.Title);
        AppendTag(sb, "artist", metadata.Artist);
        AppendTag(sb, "album", metadata.Album);
        AppendTag(sb, "date", metadata.Date);
        AppendTag(sb, "genre", metadata.Genre);
        AppendTag(sb, "comment", metadata.Comment);

        for (var i = 0; i < ordered.Count; i++)
        {
            var startMs = ordered[i].c.StartMs;
            var endMs = i + 1 < ordered.Count
                ? ordered[i + 1].c.StartMs
                : totalDurationMs;
            if (endMs < startMs)
                endMs = startMs;

            sb.Append("\n[CHAPTER]").Append('\n')
              .Append("TIMEBASE=1/1000").Append('\n')
              .Append("START=").Append(startMs.ToString(CultureInfo.InvariantCulture)).Append('\n')
              .Append("END=").Append(endMs.ToString(CultureInfo.InvariantCulture)).Append('\n')
              .Append("title=").Append(EscapeValue(ordered[i].c.Title)).Append('\n');
        }

        return sb.ToString();
    }

    private static void AppendTag(StringBuilder sb, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        sb.Append(key).Append('=').Append(EscapeValue(value.Trim())).Append('\n');
    }

    /// <summary>
    /// Strips characters that would corrupt the sidecar: CR/LF would inject extra keys
    /// or chapter blocks, and '=' is left alone (ffmpeg treats the first '=' as the
    /// separator).
    /// </summary>
    private static string EscapeValue(string value) =>
        value.Replace("\r", string.Empty, StringComparison.Ordinal)
             .Replace("\n", " ", StringComparison.Ordinal);
}