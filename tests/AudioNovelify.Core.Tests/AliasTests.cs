using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Core.Tests;

public sealed class AliasTests
{
    [Fact]
    public void ResolveTarget_follows_transitive_chain()
    {
        var map = new VoiceMap(new Dictionary<string, string>
        {
            ["YOUNG ELENA"] = "ELENA",
            ["ELENA"] = "NARRATOR",
        });
        Assert.Equal("NARRATOR", map.ResolveTarget("YOUNG ELENA"));
    }

    [Fact]
    public void ResolveTarget_breaks_cycles_to_self()
    {
        var map = new VoiceMap(new Dictionary<string, string>
        {
            ["A"] = "B",
            ["B"] = "A",
        });
        Assert.Equal("A", map.ResolveTarget("A"));
    }
}
