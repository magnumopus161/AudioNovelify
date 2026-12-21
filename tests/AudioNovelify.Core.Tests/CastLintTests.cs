using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Core.Tests;

public sealed class CastLintTests
{
    [Fact]
    public void Detect_flags_two_characters_sharing_the_same_voice()
    {
        var resolved = new[]
        {
            new ResolvedVoice("ELENA", "Bella", ""),
            new ResolvedVoice("LENA", "Bella", ""),
            new ResolvedVoice("NARRATOR", "Ryan", ""),
        };

        var issues = CastLint.DetectSameVoice(resolved);

        var issue = Assert.Single(issues);
        Assert.Equal("Bella", issue.Voice);
        Assert.Equal(["ELENA", "LENA"], issue.CharacterNames);
        Assert.Contains("casting mistake", issue.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Detect_is_case_insensitive_on_voice_id()
    {
        var resolved = new[]
        {
            new ResolvedVoice("A", "bella", ""),
            new ResolvedVoice("B", "Bella", ""),
        };

        var issues = CastLint.DetectSameVoice(resolved);

        Assert.Single(issues);
        Assert.Equal("bella", issues[0].Voice);
    }

    [Fact]
    public void Detect_does_not_flag_alias_chain_resolving_to_one_speaker()
    {
        // An alias resolving to its target is ONE character, not two: the resolver
        // collapses alias chains, so both rows report the same effective speaker.
        var resolved = new[]
        {
            new ResolvedVoice("ELENA", "Bella", ""),
            new ResolvedVoice("ELENA", "Bella", ""),
        };

        Assert.Empty(CastLint.DetectSameVoice(resolved));
    }

    [Fact]
    public void Detect_skips_characters_with_empty_voice()
    {
        var resolved = new[]
        {
            new ResolvedVoice("A", "", ""),
            new ResolvedVoice("B", "", ""),
            new ResolvedVoice("C", "   ", ""),
        };

        Assert.Empty(CastLint.DetectSameVoice(resolved));
    }

    [Fact]
    public void Detect_flags_three_way_sharing()
    {
        var resolved = new[]
        {
            new ResolvedVoice("A", "Shared", ""),
            new ResolvedVoice("B", "Shared", ""),
            new ResolvedVoice("C", "Shared", ""),
            new ResolvedVoice("D", "Own", ""),
        };

        var issues = CastLint.DetectSameVoice(resolved);

        var issue = Assert.Single(issues);
        Assert.Equal(["A", "B", "C"], issue.CharacterNames);
    }

    [Fact]
    public void LintByCharacter_maps_each_affected_character_to_its_issue()
    {
        var resolved = new[]
        {
            new ResolvedVoice("ELENA", "Bella", ""),
            new ResolvedVoice("LENA", "Bella", ""),
            new ResolvedVoice("NARRATOR", "Ryan", ""),
        };

        var map = CastLint.LintByCharacter(resolved);

        Assert.Equal(2, map.Count);
        Assert.True(map.ContainsKey("ELENA"));
        Assert.True(map.ContainsKey("LENA"));
        Assert.Equal("Bella", map["ELENA"].Voice);
        Assert.Same(map["ELENA"], map["LENA"]);
        Assert.False(map.ContainsKey("NARRATOR"));
    }

    [Fact]
    public void Detect_handles_empty_input()
    {
        Assert.Empty(CastLint.DetectSameVoice([]));
        Assert.Empty(CastLint.LintByCharacter([]));
    }
}