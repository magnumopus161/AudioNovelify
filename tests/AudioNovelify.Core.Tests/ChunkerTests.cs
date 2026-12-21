using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Core.Tests;

public sealed class ChunkerTests
{
    [Fact]
    public void GroupLines_merges_same_speaker_up_to_cap()
    {
        var lines = new[]
        {
            new ScriptChunk(0, "NARRATOR", "Hello.", "neutral", 0.2, "Calm.", "pending"),
            new ScriptChunk(1, "NARRATOR", " World.", "neutral", 0.2, "Calm.", "pending"),
            new ScriptChunk(2, "ELENA", "Ah!", "fear", 0.9, "Startled gasp.", "pending"),
        };
        var grouped = SmartChunker.GroupLines(lines, maxChars: 500);
        Assert.Equal(2, grouped.Count);
        Assert.Equal("Hello. World.", grouped[0].Text);
        Assert.Equal("ELENA", grouped[1].Speaker);
    }

    [Fact]
    public void GroupLines_speaker_boundary_ignores_case_and_padding()
    {
        var lines = new[]
        {
            new ScriptChunk(0, " Elena", "Hello.", "neutral", 0.2, "", "pending"),
            new ScriptChunk(1, "ELENA ", " World.", "neutral", 0.2, "", "pending"),
            new ScriptChunk(2, "elena", " Again.", "neutral", 0.2, "", "pending"),
            new ScriptChunk(3, "Narrator", "Different.", "neutral", 0.2, "", "pending"),
        };
        var grouped = SmartChunker.GroupLines(lines, maxChars: 500);
        Assert.Equal(2, grouped.Count);
        Assert.Equal("Hello. World. Again.", grouped[0].Text);
        Assert.Equal("Different.", grouped[1].Text);
    }

    [Fact]
    public void GroupLines_splits_oversized_line_at_sentence_boundaries()
    {
        var text = new string('a', 100) + ". " + new string('b', 100) + ". " + new string('c', 100) + ".";
        var line = new ScriptChunk(0, "NARRATOR", text, "neutral", 0.2, "Calm.", "pending");
        var pieces = SmartChunker.SplitOverlong(line, maxChars: 120);
        Assert.True(pieces.Count >= 3, $"expected at least 3 pieces, got {pieces.Count}");
        Assert.All(pieces, p => Assert.True(p.Text.Length <= 120));
        Assert.Equal(text, string.Concat(pieces.Select(p => p.Text)));
        // Metadata preserved on every piece; pause kept only on the last piece.
        Assert.All(pieces, p =>
        {
            Assert.Equal("NARRATOR", p.Speaker);
            Assert.Equal("neutral", p.Emotion);
        });
        foreach (var p in pieces.Take(pieces.Count - 1))
            Assert.Null(p.PauseAfterMs);
        Assert.Null(pieces[^1].PauseAfterMs);

        var withPause = line with { PauseAfterMs = 800 };
        var pieces2 = SmartChunker.SplitOverlong(withPause, maxChars: 120);
        foreach (var p in pieces2.Take(pieces2.Count - 1))
            Assert.Null(p.PauseAfterMs);
        Assert.Equal(800, pieces2[^1].PauseAfterMs);
    }

    [Fact]
    public void GroupLines_oversized_line_still_respects_maxChars()
    {
        var text = new string('x', 300) + "\u3002" + new string('y', 300) + "\u3002";
        var line = new ScriptChunk(0, "NARRATOR", text, "neutral", 0.2, "", "pending");
        var grouped = SmartChunker.GroupLines(new[] { line }, maxChars: 200);
        Assert.NotEmpty(grouped);
        Assert.All(grouped, g => Assert.True(g.Text.Length <= 200));
        Assert.Equal(text, string.Concat(grouped.Select(g => g.Text)));
    }

    [Fact]
    public void GroupLines_hard_splits_when_no_sentence_boundary_exists()
    {
        var text = new string('z', 250);
        var line = new ScriptChunk(0, "NARRATOR", text, "neutral", 0.2, "", "pending");
        var grouped = SmartChunker.GroupLines(new[] { line }, maxChars: 100);
        Assert.Equal(3, grouped.Count);
        Assert.Equal(text, string.Concat(grouped.Select(g => g.Text)));
    }

    [Fact]
    public void GroupLines_preserves_cjk_text()
    {
        var lines = new[]
        {
            new ScriptChunk(0, "NARRATOR", "\u4ed6\u8bf4\uff1a\u201c\u4f60\u6765\u5566\u3002", "neutral", 0.2, "", "pending"),
            new ScriptChunk(1, "NARRATOR", "\u5979\u7b11\u7740\u8d70\u4e86\u3002", "neutral", 0.2, "", "pending"),
        };
        var grouped = SmartChunker.GroupLines(lines, maxChars: 500);
        Assert.Single(grouped);
        Assert.Equal("\u4ed6\u8bf4\uff1a\u201c\u4f60\u6765\u5566\u3002\u5979\u7b11\u7740\u8d70\u4e86\u3002", grouped[0].Text);
    }

    [Fact]
    public void GroupLines_accumulates_pause_after_ms()
    {
        var lines = new[]
        {
            new ScriptChunk(0, "ELENA", "Ah!", "neutral", 0.2, "", "pending", PauseAfterMs: 300),
            new ScriptChunk(1, "ELENA", "Help!", "fear", 0.8, "", "pending", PauseAfterMs: 700),
        };
        var grouped = SmartChunker.GroupLines(lines, maxChars: 500);
        Assert.Single(grouped);
        Assert.Equal(1000, grouped[0].PauseAfterMs);
    }

    [Fact]
    public void GroupLines_pause_after_stays_null_when_no_line_sets_it()
    {
        var lines = new[]
        {
            new ScriptChunk(0, "ELENA", "A.", "neutral", 0.2, "", "pending"),
            new ScriptChunk(1, "ELENA", "B.", "neutral", 0.2, "", "pending"),
        };
        var grouped = SmartChunker.GroupLines(lines, maxChars: 500);
        Assert.Null(grouped[0].PauseAfterMs);
    }

    [Fact]
    public void GroupLines_merges_emotion_non_neutral_beats_neutral()
    {
        var lines = new[]
        {
            new ScriptChunk(0, "ELENA", "A.", "neutral", 0.5, "Gasping.", "pending"),
            new ScriptChunk(1, "ELENA", "B.", "fear", 0.9, "", "pending"),
        };
        var grouped = SmartChunker.GroupLines(lines, maxChars: 500);
        Assert.Equal("fear", grouped[0].Emotion);
        Assert.Equal(0.9, grouped[0].Intensity);
        Assert.Equal("Gasping.", grouped[0].Instruct); // first instruct kept
    }

    [Fact]
    public void GroupLines_both_non_neutral_keeps_higher_intensity()
    {
        var lines = new[]
        {
            new ScriptChunk(0, "ELENA", "A.", "fear", 0.4, "First.", "pending"),
            new ScriptChunk(1, "ELENA", "B.", "angry", 0.9, "Second.", "pending"),
        };
        var grouped = SmartChunker.GroupLines(lines, maxChars: 500);
        Assert.Equal("angry", grouped[0].Emotion);
        Assert.Equal(0.9, grouped[0].Intensity);
    }
}