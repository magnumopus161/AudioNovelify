using AudioNovelify.ChapterLib;
using AudioNovelify.Core;
using Xunit;
using Xunit.Abstractions;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// ChapterLib end-to-end: annotated rows -> chapter extraction ->
/// FFMETADATA content -> cue sheet, with realistic per-chunk durations from
/// the timeline. Pure product code; no ffmpeg process is launched.
/// </summary>
public sealed class ChapterE2E(ITestOutputHelper output)
{
    [Fact]
    public async Task Rows_ToMarkers_ToMetadata_ToCueSheet()
    {
        // Annotated rows across three chapters with measured start times.
// The extractor anchors on the earliest row with a POSITIVE start time;
        // a 0 ms anchor falls through to the group's first row.
        var rows = new List<ScriptRowInput>
        {
            new(ChapterIndex: 0, Text: "The storm arrived before dawn, and the harbor never slept.", StartMs: 500),
            new(ChapterIndex: 0, Text: "Minh climbed the lighthouse stairs two at a time.", StartMs: 12_000),
            new(ChapterIndex: 1, Text: "Lan was waiting at the top, lantern in hand.", StartMs: 45_500),
            new(ChapterIndex: 1, Text: "\"You're late,\" she said, but her voice was glad.", StartMs: 61_000),
            new(ChapterIndex: 2, Text: "The light turned, and the whole bay answered with it.", StartMs: 120_000),
            // Unclassified row: must be ignored by extraction.
            new(ChapterIndex: null, Text: "orphan row without a chapter", StartMs: null),
        };

        var extractor = new ChapterExtractor();
        var markers = await extractor.ExtractAsync(rows);

        // ---- Extraction ----
        Assert.Equal(3, markers.Count);
        Assert.Equal(500, markers[0].StartMs);
        Assert.Equal(45_500, markers[1].StartMs);
        Assert.Equal(120_000, markers[2].StartMs);
        Assert.Equal(new[] { 0, 1, 2 }, markers.Select(m => m.Index));
        // Default titles come from the generator: "Chapter N" (1-based).
        Assert.All(markers, m => Assert.StartsWith("Chapter", m.Title));

        // ---- FFMETADATA content ----
        const long totalDurationMs = 180_000;
        var metadata = new AudiobookMetadata(
            Title: "Harbor Chronicles, Volume 1",
            Artist: "Saffron Reads",
            Album: "Harbor Chronicles",
            Date: "2026",
            Genre: "Audiobook");
        var ffeMetadata = FfmpegMetadataWriter.Build(metadata, markers, totalDurationMs);

        Assert.StartsWith(";FFMETADATA1", ffeMetadata);
        Assert.Contains("title=Harbor Chronicles, Volume 1", ffeMetadata);
        Assert.Contains("artist=Saffron Reads", ffeMetadata);
        Assert.Equal(3, CountOccurrences(ffeMetadata, "[CHAPTER]"));
        Assert.Contains("TIMEBASE=1/1000", ffeMetadata);
        Assert.Contains("START=500", ffeMetadata);
        Assert.Contains("START=45500", ffeMetadata);
        Assert.Contains("START=120000", ffeMetadata);
        // Chapter ENDs chain to the next START; the last clamps to total duration.
        Assert.Contains("END=45500", ffeMetadata);
        Assert.Contains("END=120000", ffeMetadata);
        Assert.Contains("END=180000", ffeMetadata);

        var metaPath = Path.Combine(TestChapterDir, "book.txt.ffmetadata");
        Directory.CreateDirectory(TestChapterDir);
        await File.WriteAllTextAsync(metaPath, ffeMetadata);
        Assert.True(File.Exists(metaPath));

        // ---- Cue sheet ----
        var cueSheet = CueSheetWriter.Build("book.m4b", markers);
        // MM:SS:FF at 75 fps: 500 ms -> 0:00:37, 45 500 ms -> 0:45:37, 120 000 ms -> 2:00:00.
        Assert.Contains("TRACK 01 AUDIO", cueSheet);
        Assert.Contains("TRACK 03 AUDIO", cueSheet);
        Assert.Contains("  INDEX 00 0:00:37", cueSheet);
        Assert.Contains("  INDEX 00 0:45:37", cueSheet);
        Assert.Contains("  INDEX 00 2:00:00", cueSheet);
        Assert.Contains("\r\n", cueSheet); // CRLF per cue convention

        var cuePath = Path.Combine(TestChapterDir, "book.cue");
        await File.WriteAllTextAsync(cuePath, cueSheet);
        Assert.True(File.Exists(cuePath));

        output.WriteLine($"Chapter E2E complete: {markers.Count} markers, FFMETADATA + cue sheet written.");
    }

    private static string TestChapterDir =>
        Path.Combine(Path.GetTempPath(), "AudioNovelifyE2E", "chapter-" + _dirId);
    private static readonly string _dirId = Guid.NewGuid().ToString("N");

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }
}