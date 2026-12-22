using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Pronunciation.Tests;

public sealed class PronunciationTextPreprocessorTests
{
    private static PronunciationDictionary Sample() => new PronunciationDictionary(
    [
        new PronunciationEntry("Ann", "AE N", "en"),
        new PronunciationEntry("Anna", "AE N ah", "en"),
        new PronunciationEntry("Nguyen", "Ngway-yen", "vi"),
    ]);

    [Fact]
    public void Empty_dictionary_passes_text_through_unchanged_same_instance()
    {
        var text = "Hello Nguyen, hello Ann.";
        var empty = new PronunciationDictionary();
        Assert.Same(text, PronunciationTextPreprocessor.Apply(text, empty));

        // Null dictionary too.
        Assert.Same(text, PronunciationTextPreprocessor.Apply(text, null));
    }

    [Fact]
    public void No_match_returns_original_instance()
    {
        var text = "Nothing here matches.";
        Assert.Same(text, PronunciationTextPreprocessor.Apply(text, Sample()));
    }

    [Fact]
    public void Replaces_case_insensitively()
    {
        var result = PronunciationTextPreprocessor.Apply("HELLO nguyen AND ann.", Sample());
        Assert.Equal("HELLO Ngway-yen AND AE N.", result);
    }

    [Fact]
    public void Longest_match_prevents_substring_preemption()
    {
        // "Ann" would otherwise match inside "Anna".
        var result = PronunciationTextPreprocessor.Apply("Anna met Ann.", Sample());
        Assert.Equal("AE N ah met AE N.", result);
    }

    [Fact]
    public void Word_boundary_respected_not_inside_words()
    {
        // Hyphen is NOT a word character: "Anna" matches after the hyphen. "andAnn"
        // and "Ann_2" sit inside words and must not match.
        var result = PronunciationTextPreprocessor.Apply("andAnn and Ann_2 Anna", Sample());
        Assert.Equal("andAnn and Ann_2 AE N ah", result);
    }

    [Fact]
    public void Idempotent_second_apply_changes_nothing()
    {
        var once = PronunciationTextPreprocessor.Apply("Anna met Ann in Nguyen.", Sample());
        var twice = PronunciationTextPreprocessor.Apply(once, Sample());
        Assert.Equal(once, twice);
    }

    [Fact]
    public void Bracketed_markup_wraps_replacement()
    {
        var result = PronunciationTextPreprocessor.Apply(
            "Hello Ann.", Sample(), PronunciationMarkup.Bracketed);
        Assert.Equal("Hello [AE N].", result);
    }

    [Fact]
    public void Empty_or_null_text_short_circuits()
    {
        Assert.Equal("", PronunciationTextPreprocessor.Apply("", Sample()));
        Assert.Equal("", PronunciationTextPreprocessor.Apply("", null));
    }

    [Fact]
    public void Adjacent_repeats_both_replace()
    {
        var result = PronunciationTextPreprocessor.Apply("Ann-Ann", Sample());
        Assert.Equal("AE N-AE N", result);
    }
}