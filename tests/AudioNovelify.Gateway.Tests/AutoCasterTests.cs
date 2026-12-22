using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class AutoCasterTests
{
    private static CatalogVoice Voice(
        string id,
        string name,
        string gender = "",
        string age = "",
        string description = "",
        params string[] tags) =>
        new(id, name, gender, age, description, tags, UseCount: 0);

    // ------------------------------------------------------------------
    // Scoring: table-driven
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("Elena", "young woman, graceful scholar", "female", "young adult", "v-queen")]
    [InlineData("MARCUS", "gruff older soldier", "male", "senior", "v-marcus")]
    public void Rank_prefers_voice_matching_gender_age_and_name(string name, string desc, string hint, string ageHint, string expectedVoiceId)
    {
        var catalog = new[]
        {
            Voice("v-other", "Other", "female", "adult", "generic neutral voice"),
            Voice(expectedVoiceId, name, hint == "female" ? "female" : "male",
                ageHint == "young adult" ? "young" : "old",
                "matches the brief"),
        };
        var hints = new CastingHints(hint, ageHint, []);

        var ranked = AutoCaster.Rank(name, desc, hints, catalog);

        Assert.Equal(expectedVoiceId, ranked[0].Voice.VoiceId);
        Assert.True(ranked[0].Score > ranked[1].Score);
    }

    [Fact]
    public void ScoreVoice_gender_hint_adds_exactly_gender_weight_on_match()
    {
        var voice = Voice("v1", "Voice", gender: "female", description: "warm");
        var hints = new CastingHints("female", null, []);

        var (score, reasons) = AutoCaster.ScoreVoice("Any", null, hints, voice);

        Assert.Equal(AutoCaster.GenderWeight, score);
        Assert.Contains(reasons, r => r.Contains("gender"));
    }

    [Fact]
    public void ScoreVoice_opposite_gender_declared_in_catalog_scores_no_gender_bonus()
    {
        var voice = Voice("v1", "Voice", gender: "male", description: "deep");
        var hints = new CastingHints("female", null, []);

        var (score, reasons) = AutoCaster.ScoreVoice("Any", null, hints, voice);

        Assert.Equal(0.0, score);
        Assert.Contains(reasons, r => r.Contains("mismatch"));
    }

    [Fact]
    public void ScoreVoice_no_hints_with_matching_catalog_gender_scores_zero()
    {
        var voice = Voice("v1", "Voice", gender: "female");

        var (score, _) = AutoCaster.ScoreVoice("Any", null, null, voice);

        Assert.Equal(0.0, score);
    }

    [Theory]
    [InlineData("young adult", "young", AutoCaster.AgeWeight)]        // exact bucket
    [InlineData("adult", "middle_aged", AutoCaster.AgeWeight)]        // exact bucket
    [InlineData("adult", "young", AutoCaster.AgeAdjacentWeight)]      // adjacent -> half credit
    [InlineData("child", "young", AutoCaster.AgeAdjacentWeight)]      // adjacent -> half credit
    [InlineData("senior", "middle_aged", AutoCaster.AgeAdjacentWeight)] // adjacent -> half credit
    [InlineData("child", "middle_aged", 0.0)]                         // non-adjacent -> no credit
    public void ScoreVoice_age_hint_buckets(string ageHint, string voiceAge, double expected)
    {
        var voice = Voice("v1", "Voice", age: voiceAge);
        var hints = new CastingHints(null, ageHint, []);

        var (score, _) = AutoCaster.ScoreVoice("Any", null, hints, voice);

        Assert.Equal(expected, score);
    }

    [Fact]
    public void ScoreVoice_trait_keywords_add_up_to_three_hits()
    {
        var voice = Voice("v1", "Voice", description: "warm, deep and raspy delivery", tags: ["calm"]);
        var hints = new CastingHints(null, null, ["warm", "deep", "raspy", "calm", "bright"]);

        var (score, reasons) = AutoCaster.ScoreVoice("Any", null, hints, voice);

        // 4 catalog-matching traits exist; only the first 3 count.
        Assert.Equal(3 * AutoCaster.TraitWeight, score);
        Assert.Equal(3, reasons.Count(r => r.Contains("trait")));
    }

    [Fact]
    public void ScoreVoice_name_similarity_adds_name_weight()
    {
        var voice = Voice("v1", "Elena", gender: "");
        var (score, reasons) = AutoCaster.ScoreVoice("ELENA", null, null, voice);

        Assert.Equal(AutoCaster.NameWeight, score);
        Assert.Contains(reasons, r => r.Contains("resembles"));
    }

    [Fact]
    public void ScoreVoice_description_keywords_are_capped()
    {
        // Description keyword hits are Distinct()-tokenized, so the test needs
        // several DIFFERENT shared keywords to reach the cap (0.05 each, cap 0.20).
        var voice = Voice("v1", "V", description: "graceful calm poised elegant serene gentle composed refined");
        var (score, _) = AutoCaster.ScoreVoice("Any", "a graceful calm poised elegant serene gentle composed refined figure", null, voice);

        Assert.Equal(AutoCaster.DescriptionKeywordCap, score);
    }

    [Fact]
    public void ScoreVoice_total_is_clamped_to_unit_interval()
    {
        var voice = Voice("v1", "Elena", gender: "female", age: "young",
            description: "warm young narration female", tags: ["warm", "young"]);
        var hints = new CastingHints("female", "young", ["warm", "young", "narration"]);

        var (score, _) = AutoCaster.ScoreVoice("Elena", "warm young female narration", hints, voice);

        Assert.True(score <= 1.0);
        Assert.True(score > 0.9);
    }

    // ------------------------------------------------------------------
    // Ranking behavior
    // ------------------------------------------------------------------

    [Fact]
    public void Rank_sorts_descending_and_truncates_to_topN()
    {
        var catalog = new[]
        {
            Voice("v1", "Alpha", gender: "female"),
            Voice("v2", "Beta", gender: "male"),
            Voice("v3", "Gamma", gender: "female"),
        };
        var hints = new CastingHints("female", null, []);

        var ranked = AutoCaster.Rank("Hero", null, hints, catalog, topN: 2);

        Assert.Equal(2, ranked.Count);
        Assert.All(ranked, c => Assert.Contains(c.Voice.VoiceId, new[] { "v1", "v3" }));
        Assert.True(ranked[0].Score >= ranked[1].Score);
    }

    [Fact]
    public void Rank_empty_catalog_returns_empty()
    {
        Assert.Empty(AutoCaster.Rank("Hero", null, null, []));
    }

    [Fact]
    public void Rank_ties_are_deterministic_by_voice_name()
    {
        var catalog = new[]
        {
            Voice("v1", "Zeta", gender: "female"),
            Voice("v2", "Alpha", gender: "female"),
        };
        var hints = new CastingHints("female", null, []);

        var first = AutoCaster.Rank("X", null, hints, catalog).Select(c => c.Voice.VoiceId).ToList();
        var second = AutoCaster.Rank("X", null, hints, catalog).Select(c => c.Voice.VoiceId).ToList();

        Assert.Equal(first, second);
        Assert.Equal("v2", first[0]);
    }

    [Fact]
    public void Rank_null_inputs_do_not_throw()
    {
        var catalog = new[] { Voice("v1", "Voice") };
        var ranked = AutoCaster.Rank("", null, null, catalog);
        Assert.Single(ranked);
        Assert.Equal(0.0, ranked[0].Score);
    }
}