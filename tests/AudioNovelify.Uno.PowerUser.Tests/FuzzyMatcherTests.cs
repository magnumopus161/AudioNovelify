using AudioNovelify.Uno.PowerUser;
using Xunit;

namespace AudioNovelify.Uno.PowerUser.Tests;

public class FuzzyMatcherTests
{
    [Fact]
    public void EmptyQuery_MatchesEverything_Unranked()
    {
        var match = FuzzyMatcher.Score("Export SRT", "");
        Assert.Equal(0, match.Score);
        Assert.Empty(match.MatchedIndices);
    }

    [Fact]
    public void ExactPrefix_Scores()
    {
        var match = FuzzyMatcher.Score("Export SRT", "export");
        Assert.True(match.IsMatch);
        Assert.Equal(6, match.MatchedIndices.Count);
    }

    [Fact]
    public void PrefixBeatsMidString()
    {
        // Prefix: query starts at candidate index 0 (bonus).
        var prefix = FuzzyMatcher.Score("export video", "export");
        // Same letters, but starting mid-string (no prefix bonus).
        var mid = FuzzyMatcher.Score("video export", "export");
        Assert.True(prefix.IsMatch);
        Assert.True(mid.IsMatch);
        Assert.True(prefix.Score > mid.Score, $"prefix {prefix.Score} should beat mid {mid.Score}");
    }

    [Fact]
    public void WordBoundaryBeatsNonBoundary()
    {
        // "esrt": 'e' at index 0 (word start) in "Export SRT" vs a non-boundary
        // 'e' in a single long word.
        var boundary = FuzzyMatcher.Score("Export SRT", "esr");
        var plain = FuzzyMatcher.Score("desert", "esr");
        Assert.True(boundary.IsMatch);
        Assert.True(plain.IsMatch);
        Assert.True(boundary.Score > plain.Score);
    }

    [Fact]
    public void ConsecutiveRunBeatsSpacedOut()
    {
        // "srt" is a contiguous run in "srt export"; spaced-out letters in
        // "save run tasks" (s@1, r@6, t@10) incur gap penalties.
        var tight = FuzzyMatcher.Score("srt export", "srt");
        var loose = FuzzyMatcher.Score("save run tasks", "srt");
        Assert.True(tight.IsMatch);
        Assert.True(loose.IsMatch);
        Assert.True(tight.Score > loose.Score, $"tight {tight.Score} should beat loose {loose.Score}");
    }

    [Fact]
    public void NonSubsequence_DoesNotMatch()
    {
        var match = FuzzyMatcher.Score("Export SRT", "xyz");
        Assert.False(match.IsMatch);
        Assert.Empty(match.MatchedIndices);
    }

    [Fact]
    public void CaseInsensitive()
    {
        Assert.True(FuzzyMatcher.Score("Export SRT", "EXPORT").IsMatch);
        Assert.True(FuzzyMatcher.Score("export srt", "Export").IsMatch);
    }

    [Fact]
    public void RankOrdersBestFirst_DropsNonMatches_KeepsStableTies()
    {
        var commands = new[]
        {
            "Export video",        // weak for "ev"
            "Export SRT",          // prefix hit for "esr"
            "Generate images",     // no match for "esr"
            "Export subtitle",     // also matches "esr" via substring
        };

        var ranked = FuzzyMatcher.Rank(commands, "esr", c => c);

        // "Export SRT" is the only literal "esr" match; subsequence-only
        // candidates may appear but must rank below it.
        Assert.Contains("Export SRT", ranked);
        Assert.DoesNotContain("Generate images", ranked);
        Assert.Equal("Export SRT", ranked[0]);
        // Literal match beats subsequence-only matches.
        Assert.True(
            FuzzyMatcher.Score("Export video", "esr").Score
            < FuzzyMatcher.Score("Export SRT", "esr").Score);
    }

    [Fact]
    public void Rank_EmptyQuery_PreservesRegistrationOrder()
    {
        var commands = new[] { "Export SRT", "Mix BGM", "Open player" };
        var ranked = FuzzyMatcher.Rank(commands, "", c => c);
        Assert.Equal(commands, ranked);
    }

    [Fact]
    public void Rank_Ties_KeepDeclarationOrder()
    {
        var commands = new[] { "alpha one", "alpha two", "alpha three" };
        var ranked = FuzzyMatcher.Rank(commands, "alpha", c => c);
        Assert.Equal(commands, ranked);
    }

    [Fact]
    public void MatchedIndices_PointAtQueryCharacters()
    {
        var candidate = "Export SRT";
        var match = FuzzyMatcher.Score(candidate, "srt");
        Assert.True(match.IsMatch);
        for (var i = 0; i < match.MatchedIndices.Count; i++)
            Assert.Equal("srt"[i], char.ToLowerInvariant(candidate[match.MatchedIndices[i]]));
    }
}