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
}
