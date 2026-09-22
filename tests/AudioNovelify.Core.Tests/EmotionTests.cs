using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Core.Tests;

public sealed class EmotionTests
{
    [Theory]
    [InlineData("fear", true)]
    [InlineData("tender", true)]
    [InlineData("sleepy", false)]
    [InlineData("", false)]
    public void IsValid_accepts_only_taxonomy(string value, bool expected)
    {
        Assert.Equal(expected, Emotion.IsValid(value));
    }

    [Fact]
    public void All_contains_exactly_twelve()
    {
        Assert.Equal(12, Emotion.All.Count);
    }
}
