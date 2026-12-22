namespace AudioNovelify.ChapterLib;

/// <summary>
/// Seam for chapter naming. The extractor never invents titles itself; it asks this
/// interface, and the default implementation returns "Chapter N". Wire an LLM-backed
/// implementation (e.g. through the Gateway) to get generated titles without touching
/// the extractor.
/// </summary>
public interface IChapterTitleGenerator
{
    /// <summary>
    /// Returns the title for the zero-based chapter <paramref name="chapterIndex"/>,
    /// given the first script row of that chapter. Returning null or whitespace
    /// falls back to the default "Chapter N" title.
    /// </summary>
    Task<string?> GenerateTitleAsync(int chapterIndex, string firstRowText, CancellationToken ct = default);
}

/// <summary>
/// Default generator: "Chapter N" (1-based N). Deterministic, no IO. Tests and the
/// shipping default path use this.
/// </summary>
public sealed class DefaultChapterTitleGenerator : IChapterTitleGenerator
{
    public Task<string?> GenerateTitleAsync(int chapterIndex, string firstRowText, CancellationToken ct = default)
        => Task.FromResult<string?>(ChapterMarker.FormatDefaultTitle(chapterIndex));
}