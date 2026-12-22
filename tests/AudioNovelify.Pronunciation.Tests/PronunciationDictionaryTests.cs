using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Pronunciation.Tests;

public sealed class PronunciationDictionaryTests
{
    private static PronunciationDictionary Sample() => new PronunciationDictionary(
    [
        new PronunciationEntry("Ann", "AE N", "en"),
        new PronunciationEntry("Nguyen", "Ngway-yen", "vi"),
        new PronunciationEntry("Nguyen", "N-goo-yen", "en"),
    ]);

    [Fact]
    public void Lookup_is_case_insensitive()
    {
        var dict = Sample();
        Assert.Equal("Ngway-yen", dict.Lookup("nguyen", "vi")?.Phonetic);
        Assert.Equal("Ngway-yen", dict.Lookup("NGUYEN", "vi")?.Phonetic);
    }

    [Fact]
    public void Lookup_is_lang_aware_same_surface_different_phonetic()
    {
        var dict = Sample();
        Assert.Equal("Ngway-yen", dict.Lookup("Nguyen", "vi")?.Phonetic);
        Assert.Equal("N-goo-yen", dict.Lookup("Nguyen", "en")?.Phonetic);
    }

    [Fact]
    public void Lookup_falls_back_to_language_agnostic_entry()
    {
        var dict = new PronunciationDictionary(
        [
            new PronunciationEntry("Yen", "Yen"),
        ]);
        Assert.Equal("Yen", dict.Lookup("Yen", "fr")?.Phonetic);
        Assert.Equal("Yen", dict.Lookup("Yen")?.Phonetic);
    }

    [Fact]
    public void Lookup_exact_language_missing_falls_back_to_agnostic_not_other_lang()
    {
        var dict = Sample();
        // No "fr" entry and no agnostic entry for Nguyen: must not silently hand back
        // the Vietnamese or English phonetic.
        Assert.Null(dict.Lookup("Nguyen", "fr"));
    }

    [Fact]
    public void Lookup_uses_longest_match_via_preprocessor()
    {
        // Dictionary alone matches exact surfaces; longest-match selection is the
        // preprocessor's job over the same data.
        var dict = new PronunciationDictionary(
        [
            new PronunciationEntry("Ann", "AE N"),
            new PronunciationEntry("Anna", "AE N ah"),
        ]);
        var text = PronunciationTextPreprocessor.Apply("Hello Anna and Ann.", dict);
        Assert.Equal("Hello AE N ah and AE N.", text);
    }

    [Fact]
    public void Lookup_higher_priority_wins_same_surface_same_lang()
    {
        var dict = new PronunciationDictionary(
        [
            new PronunciationEntry("Ho", "H OH", "vi", 5),
        ]);
        // Same surface+lang cannot be duplicated (uniqueness), but priority ranks
        // candidates in the merged/agnostic pools deterministically:
        var merged = PronunciationDictionary.Merge(
            new PronunciationDictionary([new PronunciationEntry("Ho", "H AW", "vi", 1)]),
            dict);
        Assert.Equal("H OH", merged.Lookup("Ho", "vi")?.Phonetic);
    }

    [Fact]
    public void Lookup_returns_null_for_unknown_surface()
    {
        Assert.Null(Sample().Lookup("Zhang", "en"));
        Assert.Null(Sample().Lookup(""));
    }

    [Fact]
    public void Add_rejects_empty_phonetic()
    {
        var dict = new PronunciationDictionary();
        Assert.Throws<ArgumentException>(() => dict.Add(new PronunciationEntry("X", "   ", "en")));
    }

    [Fact]
    public void Add_rejects_empty_surface()
    {
        var dict = new PronunciationDictionary();
        Assert.Throws<ArgumentException>(() => dict.Add(new PronunciationEntry("  ", "X")));
    }

    [Fact]
    public void Add_rejects_duplicate_surface_per_language_case_insensitively()
    {
        var dict = new PronunciationDictionary();
        dict.Add(new PronunciationEntry("Nguyen", "A", "vi"));
        Assert.Throws<InvalidOperationException>(() => dict.Add(new PronunciationEntry("NGUYEN", "B", "vi")));
    }

    [Fact]
    public void Add_allows_same_surface_under_different_languages()
    {
        var dict = new PronunciationDictionary();
        dict.Add(new PronunciationEntry("Nguyen", "A", "vi"));
        dict.Add(new PronunciationEntry("Nguyen", "B", "en"));
        Assert.Equal(2, dict.Count);
    }

    [Fact]
    public void Json_round_trip_preserves_entries()
    {
        var original = Sample();
        var json = original.ToJson();
        var restored = PronunciationDictionary.FromJson(json);

        Assert.Equal(original.Count, restored.Count);
        Assert.Equal("Ngway-yen", restored.Lookup("Nguyen", "vi")?.Phonetic);
        Assert.Equal("N-goo-yen", restored.Lookup("Nguyen", "en")?.Phonetic);
        // Language tags are matched exactly (BCP-47 style): the entry is tagged "en",
        // so lookups must ask for "en" — an "EN" tag would miss the pool.
        Assert.Equal("AE N", restored.Lookup("ann", "en")?.Phonetic);
    }

    [Fact]
    public void File_round_trip_preserves_entries()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pron-dict-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "sub", "dict.json");
            Sample().Save(path);
            var restored = PronunciationDictionary.FromFile(path);
            Assert.Equal(3, restored.Count);
            Assert.Equal("Ngway-yen", restored.Lookup("Nguyen", "vi")?.Phonetic);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void FromFile_missing_file_is_empty_dictionary()
    {
        var dict = PronunciationDictionary.FromFile(
            Path.Combine(Path.GetTempPath(), "definitely-not-here-" + Guid.NewGuid().ToString("N"), "x.json"));
        Assert.True(dict.IsEmpty);
    }

    [Fact]
    public void FromJson_rejects_invalid_entries()
    {
        Assert.ThrowsAny<Exception>(() =>
            PronunciationDictionary.FromJson("""{"entries":[{"Surface":"","Phonetic":"x"}]}"""));
        Assert.ThrowsAny<Exception>(() =>
            PronunciationDictionary.FromJson("""{"entries":[{"Surface":"a","Phonetic":""}]}"""));
    }

    // ---- Inheritance merge order ----

    [Fact]
    public void Merge_project_overrides_win_over_series()
    {
        var series = new PronunciationDictionary(
        [
            new PronunciationEntry("Nguyen", "Series-Says", "vi"),
            new PronunciationEntry("Tran", "Series-Only", "vi"),
        ]);
        var project = new PronunciationDictionary(
        [
            new PronunciationEntry("Nguyen", "Project-Says", "vi"),
        ]);

        var effective = PronunciationDictionary.Merge(series, project);

        Assert.Equal("Project-Says", effective.Lookup("Nguyen", "vi")?.Phonetic);
        Assert.Equal("Series-Only", effective.Lookup("Tran", "vi")?.Phonetic);
        Assert.Equal(2, effective.Count);
    }

    [Fact]
    public void Merge_with_null_sides_is_safe()
    {
        Assert.True(PronunciationDictionary.Merge(null, null).IsEmpty);
        var series = new PronunciationDictionary([new PronunciationEntry("A", "B")]);
        Assert.Equal("B", PronunciationDictionary.Merge(series, null).Lookup("A")?.Phonetic);
        Assert.Equal("B", PronunciationDictionary.Merge(null, series).Lookup("A")?.Phonetic);
    }
}