using AudioNovelify.ChapterLib;
using Xunit;

namespace AudioNovelify.ChapterLib.Tests;

public class FfmpegMetadataWriterTests
{
    private static readonly AudiobookMetadata Meta = new(
        Title: "The Long Way Home",
        Artist: "A. Narrator",
        Album: "The Long Way Home",
        Date: "2026",
        Genre: "Audiobook");

    [Fact]
    public void Emits_header_tags_and_chapter_blocks()
    {
        var chapters = new[]
        {
            new ChapterMarker("Prologue", 0),
            new ChapterMarker("The Road", 60_000),
            new ChapterMarker("Homecoming", 180_500),
        };

        var text = FfmpegMetadataWriter.Build(Meta, chapters, totalDurationMs: 300_000);

        var expected = string.Join("\n",
            ";FFMETADATA1",
            "title=The Long Way Home",
            "artist=A. Narrator",
            "album=The Long Way Home",
            "date=2026",
            "genre=Audiobook",
            "",
            "[CHAPTER]",
            "TIMEBASE=1/1000",
            "START=0",
            "END=60000",
            "title=Prologue",
            "",
            "[CHAPTER]",
            "TIMEBASE=1/1000",
            "START=60000",
            "END=180500",
            "title=The Road",
            "",
            "[CHAPTER]",
            "TIMEBASE=1/1000",
            "START=180500",
            "END=300000",
            "title=Homecoming") + "\n";

        Assert.Equal(expected.Replace("\n", "\r\n", StringComparison.Ordinal),
            text.Replace("\n", "\r\n", StringComparison.Ordinal));
    }

    [Fact]
    public void Sorts_chapters_by_start_and_clamps_end()
    {
        var chapters = new[]
        {
            new ChapterMarker("Second", 50_000),
            new ChapterMarker("First", 0),
            new ChapterMarker("Late, past total", 400_000), // beyond total duration
        };

        var text = FfmpegMetadataWriter.Build(Meta, chapters, totalDurationMs: 100_000);

        // Sorted order: First(0), Second(50000), Late(400000 -> END clamped to START).
        Assert.Contains("START=0", text, StringComparison.Ordinal);
        Assert.Contains("END=50000", text, StringComparison.Ordinal);
        Assert.Contains("START=400000", text, StringComparison.Ordinal);
        // END is clamped to START (400000), never the smaller total duration.
        Assert.Contains("START=400000\nEND=400000", text, StringComparison.Ordinal);
        Assert.DoesNotContain("END=100000", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Omits_blank_optional_tags()
    {
        var text = FfmpegMetadataWriter.Build(
            new AudiobookMetadata("Only Title"),
            [new ChapterMarker("C1", 0)],
            totalDurationMs: 1000);

        Assert.Contains("title=Only Title", text, StringComparison.Ordinal);
        Assert.DoesNotContain("artist=", text, StringComparison.Ordinal);
        Assert.DoesNotContain("date=", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Strips_newlines_from_tag_values()
    {
        var text = FfmpegMetadataWriter.Build(
            new AudiobookMetadata("Bad\r\ninjection=title=hacked"),
            [new ChapterMarker("C1", 0)],
            totalDurationMs: 1000);

        // The injected line becomes part of the title value, not a new key.
        Assert.DoesNotContain("\ninjection=title=hacked", text, StringComparison.Ordinal);
        Assert.Contains("title=Bad injection=title=hacked", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Rejects_invalid_inputs()
    {
        var chapters = new[] { new ChapterMarker("C1", 0) };
        Assert.Throws<ArgumentException>(() =>
            FfmpegMetadataWriter.Build(new AudiobookMetadata("  "), chapters, 1000));
        Assert.Throws<ArgumentException>(() =>
            FfmpegMetadataWriter.Build(Meta, [], 1000));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FfmpegMetadataWriter.Build(Meta, chapters, -1));
        Assert.Throws<ArgumentNullException>(() =>
            FfmpegMetadataWriter.Build(null!, chapters, 1000));
    }
}

public class CueSheetWriterTests
{
    [Fact]
    public void FormatTimestamp_uses_mm_ss_ff_at_75fps()
    {
        Assert.Equal("0:00:00", CueSheetWriter.FormatTimestamp(0));
        Assert.Equal("0:00:60", CueSheetWriter.FormatTimestamp(800)); // 60 frames at 75fps = 0.8s
        Assert.Equal("1:00:00", CueSheetWriter.FormatTimestamp(60_000));
        Assert.Equal("1:01:24", CueSheetWriter.FormatTimestamp(61_333)); // 61333ms = 4599.975 frames -> floor 4599 = 1:01:24
        Assert.Equal("102:03:03", CueSheetWriter.FormatTimestamp((102 * 60 + 3) * 1000L + 53)); // frame 53/75
        Assert.Throws<ArgumentOutOfRangeException>(() => CueSheetWriter.FormatTimestamp(-1));
    }

    [Fact]
    public void Emits_track_index_pairs_sorted_and_zero_padded()
    {
        var chapters = new[]
        {
            new ChapterMarker("The Road", 60_000),
            new ChapterMarker("Prologue", 0),
        };

        var text = CueSheetWriter.Build("book.wav", chapters);

        var expected =
            "TRACK 01 AUDIO\r\n" +
            "TITLE \"Prologue\"\r\n" +
            "  INDEX 00 0:00:00\r\n" +
            "  INDEX 01 0:00:00\r\n" +
            "TRACK 02 AUDIO\r\n" +
            "TITLE \"The Road\"\r\n" +
            "  INDEX 00 1:00:00\r\n" +
            "  INDEX 01 1:00:00\r\n";
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Track_numbers_continue_past_nine()
    {
        var chapters = Enumerable.Range(0, 11)
            .Select(i => new ChapterMarker("C" + i, i * 1000L))
            .ToList();

        var text = CueSheetWriter.Build("book.wav", chapters);

        Assert.Contains("TRACK 10 AUDIO", text, StringComparison.Ordinal);
        Assert.Contains("TRACK 11 AUDIO", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Escapes_quotes_and_newlines_in_titles()
    {
        var chapters = new[] { new ChapterMarker("He said \"go\"\nthen left", 0) };
        var text = CueSheetWriter.Build("book.wav", chapters);
        // Quotes and CR/LF stripped: 'go' and 'then' join on the same line.
        Assert.Contains("TITLE \"He said gothen left\"", text, StringComparison.Ordinal);
        // The TITLE line itself carries no inner quotes.
        var titleLine = text.Split('\n').First(l => l.Contains("TITLE", StringComparison.Ordinal));
        var inner = titleLine.TrimEnd('\r').Split('"');
        Assert.Equal(3, inner.Length); // exactly the two delimiting quotes
        Assert.DoesNotContain("\"", inner[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Rejects_empty_input()
    {
        Assert.Throws<ArgumentException>(() => CueSheetWriter.Build("book.wav", []));
        Assert.Throws<ArgumentException>(() => CueSheetWriter.Build("  ", [new ChapterMarker("C1", 0)]));
    }
}
