using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

public sealed class MergerTests
{
    [Fact]
    public void Total_matches_timeline_math()
    {
        var chunks = new[]
        {
            new ScriptChunk(0, "A", "a", "neutral", 0.1, "Calm.", "done"),
            new ScriptChunk(1, "B", "b", "fear", 0.8, "Gasp.", "done"),
        };
        var total = AudioMerger.PredictTotalMs(chunks, new[] { 1000, 2000 });
        Assert.Equal(3500, total);
    }
}
