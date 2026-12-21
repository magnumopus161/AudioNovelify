using System.Text;
using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Core.Tests;

public sealed class SrtWriterTests
{
    private static ScriptChunk Chunk(int id, string speaker, string text, int? pauseAfterMs = null) =>
        new(id, speaker, text, "neutral", 0.5, string.Empty, "done", pauseAfterMs);

    [Fact]
    public void Empty_timeline_produces_empty_string()
    {
        Assert.Equal(string.Empty, SrtWriter.Write(Array.Empty<SrtCue>()));
        Assert.Equal(string.Empty, SrtWriter.FromChunks(Array.Empty<ScriptChunk>(), Array.Empty<int>()));
    }

    [Fact]
    public void Cues_are_numbered_in_input_order()
    {
        var srt = SrtWriter.Write(new[]
        {
            new SrtCue(1000, 2500, "second line"),
            new SrtCue(3000, 4000, "third line"),
            new SrtCue(0, 999, "first line"),
        });

        var blocks = srt.Split("\r\n\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, blocks.Length);
        Assert.Equal("1\r\n00:00:01,000 --> 00:00:02,500\r\nsecond line", blocks[0]);
        Assert.Equal("2\r\n00:00:03,000 --> 00:00:04,000\r\nthird line", blocks[1]);
        Assert.Equal("3\r\n00:00:00,000 --> 00:00:00,999\r\nfirst line", blocks[2]);
    }

    [Fact]
    public void Timestamp_format_is_zero_padded_HH_MM_SS_mmm()
    {
        Assert.Equal("00:00:00,000", SrtWriter.FormatTimestamp(0));
        Assert.Equal("00:00:01,000", SrtWriter.FormatTimestamp(1000));
        Assert.Equal("00:01:00,500", SrtWriter.FormatTimestamp(60_000 + 500));
        Assert.Equal("01:00:00,000", SrtWriter.FormatTimestamp(3_600_000));
        Assert.Equal("23:59:59,999", SrtWriter.FormatTimestamp(((23 * 60 + 59) * 60 + 59) * 1000 + 999));
    }

    [Fact]
    public void Timestamp_supports_more_than_99_hours()
    {
        var ms = ((150 * 60 + 30) * 60 + 45) * 1000; // 150:30:45
        Assert.Equal("150:30:45,000", SrtWriter.FormatTimestamp(ms));
    }

    [Fact]
    public void Negative_times_are_clamped_to_zero()
    {
        Assert.Equal("00:00:00,000", SrtWriter.FormatTimestamp(-5000));
    }

    [Fact]
    public void Cues_are_separated_by_blank_lines_with_CRLF()
    {
        var srt = SrtWriter.Write(new[]
        {
            new SrtCue(0, 1000, "one"),
            new SrtCue(1000, 2000, "two"),
        });

        Assert.DoesNotContain("\n", srt.Replace("\r\n", string.Empty), StringComparison.Ordinal);
        Assert.EndsWith("\r\n\r\n", srt, StringComparison.Ordinal);
        Assert.Contains("\r\n\r\n2\r\n", srt, StringComparison.Ordinal);
    }

    [Fact]
    public void Unicode_text_round_trips_and_encodes_without_BOM()
    {
        var srt = SrtWriter.Write(new[]
        {
            new SrtCue(0, 1000, "Tiếng Việt có dấu: xin chào thế giới"),
            new SrtCue(1000, 2000, "中文・日本語・한국어"),
        });

        Assert.Contains("xin chào thế giới", srt, StringComparison.Ordinal);
        Assert.Contains("中文・日本語・한국어", srt, StringComparison.Ordinal);

        var bytes = SrtWriter.ToUtf8Bytes(srt);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal(srt, Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void Speaker_labels_toggle()
    {
        var cues = new[] { new SrtCue(0, 1000, "Hello there.", "Alice") };

        var off = SrtWriter.Write(cues, includeSpeakerLabels: false);
        Assert.Equal("Hello there.", off.Split("\r\n")[2]);

        var on = SrtWriter.Write(cues, includeSpeakerLabels: true);
        Assert.Equal("Alice: Hello there.", on.Split("\r\n")[2]);
    }

    [Fact]
    public void Speaker_label_goes_on_first_line_only()
    {
        var srt = SrtWriter.Write(
            new[] { new SrtCue(0, 1000, "line one\nline two", "Bob") },
            includeSpeakerLabels: true);

        var block = srt.Split("\r\n\r\n", StringSplitOptions.RemoveEmptyEntries)[0];
        // The cue body keeps its own CRLF line break, label only on the first line.
        Assert.Equal("1\r\n00:00:00,000 --> 00:00:01,000\r\nBob: line one\r\nline two", block);
    }

    [Fact]
    public void Empty_and_whitespace_only_cues_are_omitted()
    {
        var srt = SrtWriter.Write(new[]
        {
            new SrtCue(0, 500, "kept"),
            new SrtCue(500, 1000, "   "),
            new SrtCue(1000, 1500, ""),
        });

        Assert.Equal(
            "1\r\n00:00:00,000 --> 00:00:00,500\r\nkept\r\n\r\n",
            srt);
        // Exactly one cue remains.
        Assert.Single(srt.Split("\r\n\r\n", StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void Omitted_cues_do_not_consume_numbers()
    {
        var srt = SrtWriter.Write(new[]
        {
            new SrtCue(0, 500, "first"),
            new SrtCue(500, 1000, ""),
            new SrtCue(1000, 1500, "second"),
        });

        Assert.Contains("2\r\n", srt, StringComparison.Ordinal);
        Assert.DoesNotContain("3\r\n", srt, StringComparison.Ordinal);
    }

    [Fact]
    public void FromChunks_uses_timeline_gaps_for_timing()
    {
        var chunks = new[]
        {
            Chunk(1, "Alice", "one"),
            Chunk(2, "Alice", "two"),
        };
        var srt = SrtWriter.FromChunks(chunks, new[] { 1000, 2000 });

        Assert.Contains("00:00:00,000 --> 00:00:01,000", srt, StringComparison.Ordinal);
        // No explicit pause: same-speaker gap 250ms, so cue 2 runs 1250 -> 3250.
        Assert.Contains("00:00:01,250 --> 00:00:03,250", srt, StringComparison.Ordinal);
    }

    [Fact]
    public void FromChunks_honors_explicit_pause_after_ms()
    {
        var chunks = new[]
        {
            Chunk(1, "Alice", "one", pauseAfterMs: 700),
            Chunk(2, "Bob", "two"),
        };
        var srt = SrtWriter.FromChunks(chunks, new[] { 1000, 2000 });

        // Explicit PauseAfterMs=700 wins over the speaker-change 500ms default.
        Assert.Contains("00:00:01,700 --> 00:00:03,700", srt, StringComparison.Ordinal);
    }

    [Fact]
    public void FromChunks_carries_speaker_labels_when_enabled()
    {
        var chunks = new[] { Chunk(1, "Narrator", "Once upon a time") };
        var srt = SrtWriter.FromChunks(chunks, new[] { 2000 }, includeSpeakerLabels: true);

        Assert.Contains("Narrator: Once upon a time", srt, StringComparison.Ordinal);
    }

    [Fact]
    public void FromChunks_rejects_mismatched_durations()
    {
        var chunks = new[] { Chunk(1, "Alice", "one") };
        Assert.Throws<ArgumentException>(() => SrtWriter.FromChunks(chunks, new[] { 1000, 2000 }));
    }

    [Fact]
    public void Long_text_survives_intact_inside_one_cue()
    {
        var longText = string.Concat(Enumerable.Repeat("word ", 2000)).Trim();
        var srt = SrtWriter.Write(new[] { new SrtCue(0, 60_000, longText) });

        Assert.Contains(longText, srt, StringComparison.Ordinal);
    }

    [Fact]
    public void Stray_BOM_inside_cue_text_is_stripped()
    {
        var srt = SrtWriter.Write(new[] { new SrtCue(0, 1000, "\uFEFFhidden") });

        Assert.DoesNotContain("\uFEFF", srt, StringComparison.Ordinal);
    }

    [Fact]
    public void Null_arguments_throw()
    {
        Assert.Throws<ArgumentNullException>(() => SrtWriter.Write(null!));
        Assert.Throws<ArgumentNullException>(() => SrtWriter.FromChunks(null!, new[] { 1 }));
        Assert.Throws<ArgumentNullException>(() => SrtWriter.FromChunks(Array.Empty<ScriptChunk>(), null!));
    }
}