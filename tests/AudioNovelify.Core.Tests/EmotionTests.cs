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
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void IsValid_accepts_only_taxonomy(string? value, bool expected)
    {
        Assert.Equal(expected, Emotion.IsValid(value));
    }

    [Theory]
    [InlineData("Fear")]
    [InlineData("ANGRY")]
    [InlineData("  Tender  ")]
    public void IsValid_is_case_insensitive_and_trims(string value)
    {
        Assert.True(Emotion.IsValid(value));
    }

    [Theory]
    [InlineData("Fear", "fear")]
    [InlineData("ANGRY", "angry")]
    [InlineData("  Hope ", "hope")]
    [InlineData("sleepy", null)]
    [InlineData(null, null)]
    public void Normalize_lowercases_valid_and_rejects_invalid(string? value, string? expected)
    {
        Assert.Equal(expected, Emotion.Normalize(value));
    }

    [Fact]
    public void All_contains_exactly_twelve()
    {
        Assert.Equal(12, Emotion.All.Count);
    }
}