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
            new ScriptChunk(0, "NARRATOR", "Hello. ", "neutral", 0.2, "Calm.", "pending"),
            new ScriptChunk(1, "NARRATOR", "World.", "neutral", 0.2, "Calm.", "pending"),
            new ScriptChunk(2, "ELENA", "Ah!", "fear", 0.9, "Startled gasp.", "pending"),
        };
        var grouped = SmartChunker.GroupLines(lines, maxChars: 500);
        Assert.Equal(2, grouped.Count);
        Assert.Equal("Hello. World.", grouped[0].Text);
        Assert.Equal("ELENA", grouped[1].Speaker);
    }

    [Fact]
    public void GroupLines_joins_with_exactly_one_space()
    {
        var lines = new[]
        {
            new ScriptChunk(0, "NARRATOR", "Hello", "neutral", 0.2, "Calm.", "pending"),
            new ScriptChunk(1, "NARRATOR", "World", "neutral", 0.2, "Calm.", "pending"),
        };
        var grouped = SmartChunker.GroupLines(lines, maxChars: 500);
        Assert.Single(grouped);
        Assert.Equal("Hello World", grouped[0].Text);
    }

    [Fact]
    public void GroupLines_splits_when_cap_exceeded()
    {
        var lines = new[]
        {
            new ScriptChunk(0, "NARRATOR", new string('a', 300), "neutral", 0.2, "Calm.", "pending"),
            new ScriptChunk(1, "NARRATOR", new string('b', 300), "neutral", 0.2, "Calm.", "pending"),
        };
        var grouped = SmartChunker.GroupLines(lines, maxChars: 500);
        Assert.Equal(2, grouped.Count);
    }
}
