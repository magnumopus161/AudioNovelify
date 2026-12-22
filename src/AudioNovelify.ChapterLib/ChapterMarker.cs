using System.Globalization;

namespace AudioNovelify.ChapterLib;

/// <summary>
/// One chapter of an audiobook: where it starts and what it is called.
/// Pure data; every producer (extractor, hand-edited UI, importers) emits these and
/// every consumer (M4bBuilder, CueSheetWriter, ChapterImageStore) reads them.
/// <see cref="Subtitle"/> and <see cref="ChapterImagePath"/> are optional; a marker
/// without them exports fine.
/// </summary>
public sealed class ChapterMarker : IEquatable<ChapterMarker>
{
    /// <summary>Title fallback used when no title is supplied: "Chapter 1", "Chapter 2", ...</summary>
    public const string DefaultTitle = "Chapter";

    private readonly string? _title;

    /// <summary>
    /// Optional scene image for this chapter. Absolute path; consumed by
    /// <see cref="ChapterImageStore"/> when embedding attached pictures.
    /// </summary>
    public string? ChapterImagePath { get; }

    /// <summary>
    /// Zero-based chapter ordinal, i.e. position in a sorted marker list. Used for
    /// default titles and cue-sheet track numbers.
    /// </summary>
    public int Index { get; init; }

    /// <summary>Second line (e.g. a source-section name); optional.</summary>
    public string? Subtitle { get; }

    /// <summary>Chapter start inside the merged master, milliseconds from zero.</summary>
    public long StartMs { get; }

    /// <summary>
    /// Chapter title; never null or whitespace. When no explicit title was supplied,
    /// this renders the positional "Chapter N" fallback for the current <see cref="Index"/>.
    /// </summary>
    public string Title => _title ?? FormatDefaultTitle(Index);

    /// <summary>
    /// Whether an explicit (non-blank) title was supplied. False means the title
    /// renders from the positional "Chapter N" fallback.
    /// </summary>
    public bool HasExplicitTitle => _title is not null;

    public ChapterMarker(string? title, long startMs, string? subtitle = null, string? chapterImagePath = null)
    {
        _title = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        if (startMs < 0)
            throw new ArgumentOutOfRangeException(nameof(startMs), "Chapter start must be non-negative.");
        StartMs = startMs;
        Subtitle = string.IsNullOrWhiteSpace(subtitle) ? null : subtitle.Trim();
        ChapterImagePath = string.IsNullOrWhiteSpace(chapterImagePath) ? null : chapterImagePath.Trim();
    }

    /// <summary>Private copy ctor for <see cref="With"/>; keeps init-only Index settable.</summary>
    private ChapterMarker(ChapterMarker other, int index)
    {
        _title = other._title;
        StartMs = other.StartMs;
        Subtitle = other.Subtitle;
        ChapterImagePath = other.ChapterImagePath;
        Index = index;
    }

    /// <summary>Renders the default "Chapter N" title for a zero-based index (N is 1-based).</summary>
    public static string FormatDefaultTitle(int zeroBasedIndex)
    {
        if (zeroBasedIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(zeroBasedIndex), "Index must be zero-based and non-negative.");
        return DefaultTitle + " " + (zeroBasedIndex + 1).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Composes the displayed title including the subtitle, or just the title.</summary>
    public string DisplayTitle => string.IsNullOrEmpty(Subtitle) ? Title : Title + " – " + Subtitle;

    /// <summary>Returns a copy with a new positional index (used after sorting).</summary>
    public ChapterMarker With(int newIndex) => new(this, newIndex);

    public bool Equals(ChapterMarker? other) =>
        other is not null
        && string.Equals(_title, other._title, StringComparison.Ordinal)
        && StartMs == other.StartMs
        && string.Equals(Subtitle, other.Subtitle, StringComparison.Ordinal)
        && string.Equals(ChapterImagePath, other.ChapterImagePath, StringComparison.Ordinal)
        && Index == other.Index;

    public override bool Equals(object? obj) => Equals(obj as ChapterMarker);

    public override int GetHashCode() => HashCode.Combine(_title, StartMs, Subtitle, ChapterImagePath, Index);

    public override string ToString() =>
        string.Format(CultureInfo.InvariantCulture, "[{0}] {1} @ {2}ms", Index, Title, StartMs);
}