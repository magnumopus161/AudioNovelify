using AudioNovelify.ChapterLib;
using Xunit;

namespace AudioNovelify.ChapterLib.Tests;

public class ChapterMarkerTests
{
    [Fact]
    public void Ctor_trims_title_and_rejects_negative_start()
    {
        var m = new ChapterMarker("  The Beginning  ", 1500);
        Assert.Equal("The Beginning", m.Title);
        Assert.Equal(1500, m.StartMs);
        Assert.Null(m.Subtitle);
        Assert.Null(m.ChapterImagePath);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ChapterMarker("x", -1));
    }

    [Fact]
    public void Ctor_blank_title_falls_back_and_is_never_null_or_empty()
    {
        var m = new ChapterMarker("   ", 0);
        Assert.False(string.IsNullOrWhiteSpace(m.Title));
    }

    [Fact]
    public void FormatDefaultTitle_is_one_based()
    {
        Assert.Equal("Chapter 1", ChapterMarker.FormatDefaultTitle(0));
        Assert.Equal("Chapter 12", ChapterMarker.FormatDefaultTitle(11));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChapterMarker.FormatDefaultTitle(-1));
    }

    [Fact]
    public void DisplayTitle_appends_subtitle_with_en_dash()
    {
        var m = new ChapterMarker("Two", 0, "The Road South");
        Assert.Equal("Two " + (char)0x2013 + " The Road South", m.DisplayTitle);
        Assert.Equal("Two", new ChapterMarker("Two", 0).DisplayTitle);
    }

    [Fact]
    public void With_repositions_index_without_mutating_other_fields()
    {
        var m = new ChapterMarker("One", 100, "sub", "/img.png");
        var moved = m.With(5);
        Assert.Equal(5, moved.Index);
        Assert.Equal("One", moved.Title);
        Assert.Equal(100, moved.StartMs);
        Assert.Equal("sub", moved.Subtitle);
        Assert.Equal("/img.png", moved.ChapterImagePath);
    }
}

public class ChapterExtractorTests
{
    private static ScriptRowInput Row(int? chapter, string text, long? startMs) =>
        new(chapter, text, startMs);

    [Fact]
    public async Task Groups_rows_by_chapter_first_row_wins()
    {
        var extractor = new ChapterExtractor();
        var rows = new[]
        {
            Row(0, "alpha start", 0),
            Row(0, "alpha second", 5000),
            Row(1, "beta start", 60000),
            Row(1, "beta second", 70000),
        };

        var markers = await extractor.ExtractAsync(rows);

        // The anchor is the earliest POSITIVE start of the chapter (start 0 means
        // "no timing", so 5000 wins over 0 for chapter 0).
        Assert.Equal(2, markers.Count);
        Assert.Equal(5000, markers[0].StartMs);
        Assert.Equal(60000, markers[1].StartMs);
    }

    [Fact]
    public async Task Ignores_rows_with_null_chapter_index()
    {
        var extractor = new ChapterExtractor();
        var rows = new[]
        {
            Row(null, "unassigned", 0),
            Row(null, "also unassigned", 10),
            Row(0, "real", 20000),
        };

        var markers = await extractor.ExtractAsync(rows);

        Assert.Single(markers);
        Assert.Equal(20000, markers[0].StartMs);
    }

    [Fact]
    public async Task Handles_gaps_and_non_zero_base_chapter_indexes()
    {
        var extractor = new ChapterExtractor();
        var rows = new[]
        {
            Row(2, "chapter two", 30000),
            Row(7, "chapter seven", 90000),
            Row(3, "chapter three", 60000),
        };

        var markers = await extractor.ExtractAsync(rows);

        // Gaps (0,1,4,5,6 missing) do not matter: three present indexes -> three markers,
        // sorted by start time.
        Assert.Equal(3, markers.Count);
        Assert.Equal(new long[] { 30000, 60000, 90000 }, markers.Select(m => m.StartMs).ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, markers.Select(m => m.Index).ToArray());
    }

    [Fact]
    public async Task Treats_null_or_nonpositive_start_as_zero()
    {
        var extractor = new ChapterExtractor();
        var rows = new[]
        {
            Row(0, "no timing", null),
            Row(1, "negative timing", -5),
        };

        var markers = await extractor.ExtractAsync(rows);

        Assert.Equal(2, markers.Count);
        Assert.All(markers, m => Assert.Equal(0, m.StartMs));
        // Ties resolve by ascending chapter index.
        Assert.Equal(0, markers[0].Index);
        Assert.Equal(1, markers[1].Index);
    }

    [Fact]
    public async Task Anchor_is_earliest_positive_start_not_first_listed_row()
    {
        var extractor = new ChapterExtractor();
        var rows = new[]
        {
            Row(0, "late row", 50000),
            Row(0, "early row", 10000),
            Row(0, "no timing", null),
        };

        var markers = await extractor.ExtractAsync(rows);

        Assert.Single(markers);
        Assert.Equal(10000, markers[0].StartMs);
    }

    [Fact]
    public async Task Uses_custom_title_generator_and_falls_back_on_null()
    {
        var generator = new RecordingTitleGenerator(map: new Dictionary<int, string?>
        {
            [0] = "The Morning Ferry",
            [1] = null, // must fall back to positional default
            [2] = "   ", // whitespace must also fall back
        });
        var extractor = new ChapterExtractor(generator);
        var rows = new[]
        {
            Row(0, "a", 0),
            Row(1, "b", 1000),
            Row(2, "c", 2000),
        };

        var markers = await extractor.ExtractAsync(rows);

        Assert.Equal("The Morning Ferry", markers[0].Title);
        Assert.Equal("Chapter 2", markers[1].Title);
        Assert.Equal("Chapter 3", markers[2].Title);
        Assert.Equal(new[] { 0, 1, 2 }, generator.RequestedIndexes.ToArray());
    }

    [Fact]
    public async Task Default_generator_produces_chapter_n_titles()
    {
        var extractor = new ChapterExtractor();
        var rows = new[] { Row(0, "a", 0), Row(1, "b", 1000) };

        var markers = await extractor.ExtractAsync(rows);

        Assert.Equal("Chapter 1", markers[0].Title);
        Assert.Equal("Chapter 2", markers[1].Title);
    }

    [Fact]
    public async Task Empty_and_null_input()
    {
        var extractor = new ChapterExtractor();
        Assert.Empty(await extractor.ExtractAsync([]));
        await Assert.ThrowsAsync<ArgumentNullException>(() => extractor.ExtractAsync(null!));
    }

    private sealed class RecordingTitleGenerator(Dictionary<int, string?> map) : IChapterTitleGenerator
    {
        public List<int> RequestedIndexes { get; } = [];

        public Task<string?> GenerateTitleAsync(int chapterIndex, string firstRowText, CancellationToken ct = default)
        {
            RequestedIndexes.Add(chapterIndex);
            return Task.FromResult(map.TryGetValue(chapterIndex, out var t) ? t : "Chapter " + (chapterIndex + 1));
        }
    }
}
