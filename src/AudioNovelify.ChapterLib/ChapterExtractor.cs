namespace AudioNovelify.ChapterLib;

/// <summary>
/// One annotated script row as the extractor sees it. Deliberately a plain local record
/// instead of Infrastructure's ScriptRow (EF entity): callers project from
/// <c>ScriptRow</c> / <c>ScriptChunk</c> with an object initializer, so ChapterLib never
/// references the data layer.
/// </summary>
/// <param name="ChapterIndex">
/// Zero-based chapter position (the M0 schema's <c>ScriptRow.ChapterIndex</c>).
/// Null means "unassigned"; unassigned rows are ignored by the extractor.
/// </param>
/// <param name="Text">Row text; fed to the title generator as context.</param>
/// <param name="StartMs">
/// Rendered start time of this row inside the merged master, milliseconds. Null or
/// negative counts contribute nothing to the timeline (treated as start 0).
/// </param>
public sealed record ScriptRowInput(
    int? ChapterIndex,
    string Text,
    long? StartMs);

/// <summary>
/// Builds chapter markers from annotated script rows grouped by chapter index.
/// Rules:
/// <list type="bullet">
/// <item>Rows with a null <see cref="ScriptRowInput.ChapterIndex"/> are ignored.</item>
/// <item>The first row of each chapter (earliest positive StartMs in input order,
/// else the group's first row) defines the chapter start and seeds the title generator.</item>
/// <item>Chapter indexes may have gaps (missing chapters) and need not start at 0;
/// each present index becomes exactly one marker.</item>
/// <item>Output is sorted by start time; ties resolve by ascending chapter index.</item>
/// <item>Titles come from <see cref="IChapterTitleGenerator"/>; null/whitespace results
/// fall back to "Chapter N" where N is the marker's position (1-based).</item>
/// </list>
/// </summary>
public sealed class ChapterExtractor
{
    private readonly IChapterTitleGenerator _titles;

    public ChapterExtractor(IChapterTitleGenerator? titles = null)
    {
        _titles = titles ?? new DefaultChapterTitleGenerator();
    }

    /// <summary>
    /// Extracts markers from <paramref name="rows"/>. Returns markers sorted by start
    /// time (ties by ascending chapter index), with <see cref="ChapterMarker.Index"/>
    /// assigned 0..N-1 in output order.
    /// </summary>
    public async Task<IReadOnlyList<ChapterMarker>> ExtractAsync(
        IReadOnlyList<ScriptRowInput> rows,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);

        // Group by chapter index, keeping first-seen chapter order for stable output.
        var groups = new Dictionary<int, List<ScriptRowInput>>();
        foreach (var row in rows)
        {
            if (row.ChapterIndex is not int chapter)
                continue;
            if (!groups.TryGetValue(chapter, out var list))
            {
                list = [];
                groups[chapter] = list;
            }
            list.Add(row);
        }

        // Anchor per chapter: earliest row with a positive start time (input order on
        // ties), else the group's first row (start 0).
        var anchors = new List<(int Chapter, ScriptRowInput Row)>();
        foreach (var (chapter, list) in groups)
        {
            var anchor = list
                .Select((r, i) => (r, i))
                .Where(x => x.r.StartMs is > 0)
                .OrderBy(x => x.r.StartMs!.Value)
                .ThenBy(x => x.i)
                .Select(x => x.r)
                .FirstOrDefault()
                ?? list[0];
            anchors.Add((chapter, anchor));
        }

        var built = new List<(ChapterMarker Marker, int Chapter)>();
        foreach (var (chapter, row) in anchors)
        {
            var startMs = row.StartMs is > 0 ? row.StartMs!.Value : 0L;
            var title = await _titles
                .GenerateTitleAsync(chapter, row.Text ?? string.Empty, ct)
                .ConfigureAwait(false);
            built.Add((new ChapterMarker(title, startMs), chapter));
        }

        var ordered = built
            .OrderBy(x => x.Marker.StartMs)
            .ThenBy(x => x.Chapter)
            .ToList();

        var result = new List<ChapterMarker>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var (marker, _) = ordered[i];
            // Index (positional) is assigned after sorting; EffectiveTitle renders the
            // positional "Chapter N" fallback for untitled markers.
            result.Add(marker.With(i));
        }

        return result;
    }
}