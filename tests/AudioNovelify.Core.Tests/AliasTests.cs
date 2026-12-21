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

    [Fact]
    public void VoiceMap_copies_constructor_dictionary()
    {
        var source = new Dictionary<string, string>
        {
            ["A"] = "B",
        };
        var map = new VoiceMap(source);
        source["B"] = "C"; // mutate caller's dictionary after construction
        Assert.Equal("B", map.ResolveTarget("A")); // map keeps the snapshot
    }

    [Fact]
    public void ResolveTarget_is_case_insensitive()
    {
        var map = new VoiceMap(new Dictionary<string, string>
        {
            ["Young Elena"] = "Elena",
        });
        Assert.Equal("Elena", map.ResolveTarget("YOUNG ELENA"));
    }
}
