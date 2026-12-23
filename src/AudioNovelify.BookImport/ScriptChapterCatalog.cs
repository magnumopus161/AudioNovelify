using AudioNovelify.ChapterLib;

namespace AudioNovelify.BookImport;

/// <summary>A chapter that has annotated script rows.</summary>
public sealed record ScriptChapter(int ChapterIndex, string Title);

/// <summary>Lists the chapters of an annotated script, titled from the source text.</summary>
public static class ScriptChapterCatalog
{
    public static async Task<IReadOnlyList<ScriptChapter>> BuildAsync(
        IReadOnlyList<(int? ChapterIndex, string Text)> rows,
        IReadOnlyList<BookChapter> sourceChapters,
        CancellationToken ct = default)
    {
        // Rows have no render times yet, so the extractor orders markers by chapter index.
        var markers = await new ChapterExtractor(new SourceTitles(sourceChapters))
            .ExtractAsync(rows.Select(r => new ScriptRowInput(r.ChapterIndex, r.Text, null)).ToList(), ct)
            .ConfigureAwait(false);
        var indexes = rows.Select(r => r.ChapterIndex).OfType<int>().Distinct().Order();
        return indexes.Zip(markers, (index, marker) => new ScriptChapter(index, marker.Title)).ToList();
    }

    private sealed class SourceTitles(IReadOnlyList<BookChapter> chapters) : IChapterTitleGenerator
    {
        public Task<string?> GenerateTitleAsync(int chapterIndex, string firstRowText, CancellationToken ct = default) =>
            Task.FromResult<string?>(chapterIndex < chapters.Count
                ? chapters[chapterIndex].Title
                : ChapterMarker.FormatDefaultTitle(chapterIndex));
    }
}
