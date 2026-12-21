using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Core.Tests;

public sealed class TimelineTests
{
    [Fact]
    public void ComputeStarts_applies_pause_rules_and_override()
    {
        var chunks = new[]
        {
            new ScriptChunk(0, "NARRATOR", "A.", "neutral", 0.2, "Calm.", "done"),
            new ScriptChunk(1, "NARRATOR", "B.", "neutral", 0.2, "Calm.", "done", PauseAfterMs: 1000),
            new ScriptChunk(2, "ELENA", "C.", "fear", 0.9, "Gasp.", "done"),
        };
        var durationsMs = new[] { 1000, 1000, 1000 };
        var starts = Timeline.ComputeStarts(chunks, durationsMs);
        Assert.Equal(new[] { 0, 1250, 3250 }, starts);
    }

    [Fact]
    public void ComputeStarts_empty_input_returns_empty()
    {
        var starts = Timeline.ComputeStarts(
            Array.Empty<ScriptChunk>(),
            Array.Empty<int>());
        Assert.Empty(starts);
    }

    [Fact]
    public void ComputeStarts_rejects_length_mismatch()
    {
        var chunks = new[]
        {
            new ScriptChunk(0, "A", "x", "neutral", 0.2, "", "pending"),
            new ScriptChunk(1, "B", "y", "neutral", 0.2, "", "pending"),
        };
        var ex = Assert.Throws<ArgumentException>(
            () => Timeline.ComputeStarts(chunks, new[] { 100 }));
        Assert.Contains("duration", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ComputeStarts_clamps_negative_durations_and_pauses()
    {
        var chunks = new[]
        {
            new ScriptChunk(0, "A", "x", "neutral", 0.2, "", "pending", PauseAfterMs: -500),
            new ScriptChunk(1, "A", "y", "neutral", 0.2, "", "pending"),
        };
        var starts = Timeline.ComputeStarts(chunks, new[] { -100, 500 });
        Assert.Equal(0, starts[0]);
        Assert.Equal(0, starts[1]); // negative pause and negative duration clamp to zero
    }

    [Fact]
    public void ComputeStarts_speaker_match_is_case_insensitive()
    {
        var chunks = new[]
        {
            new ScriptChunk(0, "elena", "x", "neutral", 0.2, "", "pending"),
            new ScriptChunk(1, "ELENA", "y", "neutral", 0.2, "", "pending"),
        };
        var starts = Timeline.ComputeStarts(chunks, new[] { 1000, 1000 });
        Assert.Equal(1250, starts[1]); // same-speaker pause, not between-speaker
    }
}