using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Pronunciation.Tests;

public sealed class PronunciationStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly PronunciationDictionaryStore _store;

    public PronunciationStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pron-store-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new PronunciationDictionaryStore(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    [Fact]
    public void Load_missing_returns_empty_dictionary()
    {
        Assert.True(_store.LoadSeries(1).IsEmpty);
        Assert.True(_store.LoadProject(1).IsEmpty);
        Assert.Null(_store.LoadEffective(null, null));
    }

    [Fact]
    public void Save_then_load_round_trips()
    {
        var dict = new PronunciationDictionary(
        [
            new PronunciationEntry("Nguyen", "Ngway-yen", "vi"),
        ]);
        _store.SaveSeries(7, dict);
        var loaded = _store.LoadSeries(7);
        Assert.Equal("Ngway-yen", loaded.Lookup("Nguyen", "vi")?.Phonetic);
    }

    [Fact]
    public void Effective_dictionary_series_base_project_overrides_win()
    {
        _store.SaveSeries(3, new PronunciationDictionary(
        [
            new PronunciationEntry("Nguyen", "Series-Says", "vi"),
            new PronunciationEntry("Tran", "Series-Only", "vi"),
        ]));
        _store.SaveProject(11, new PronunciationDictionary(
        [
            new PronunciationEntry("Nguyen", "Project-Says", "vi"),
        ]));

        var effective = _store.LoadEffective(11, 3);

        Assert.NotNull(effective);
        Assert.Equal("Project-Says", effective!.Lookup("Nguyen", "vi")?.Phonetic);
        Assert.Equal("Series-Only", effective.Lookup("Tran", "vi")?.Phonetic);
    }

    [Fact]
    public void Effective_without_series_returns_project_only()
    {
        _store.SaveProject(11, new PronunciationDictionary(
        [
            new PronunciationEntry("Ann", "AE N", "en"),
        ]));
        var effective = _store.LoadEffective(11, null);
        Assert.Equal("AE N", effective!.Lookup("Ann", "en")?.Phonetic);
    }

    [Fact]
    public void Preprocess_applies_effective_dictionary_to_text()
    {
        _store.SaveSeries(3, new PronunciationDictionary(
        [
            new PronunciationEntry("Nguyen", "Ngway-yen", "vi"),
        ]));
        var text = _store.Preprocess("Ms. Nguyen arrived.", null, 3);
        Assert.Equal("Ms. Ngway-yen arrived.", text);
    }

    [Fact]
    public void Preprocess_without_any_dictionary_passes_through_same_instance()
    {
        var text = "Plain text.";
        Assert.Same(text, _store.Preprocess(text, null, null));
    }

    [Fact]
    public void Delete_project_and_series_remove_files()
    {
        _store.SaveProject(5, new PronunciationDictionary([new PronunciationEntry("A", "B")]));
        _store.SaveSeries(5, new PronunciationDictionary([new PronunciationEntry("A", "B")]));

        Assert.True(_store.DeleteProject(5));
        Assert.True(_store.DeleteSeries(5));
        Assert.False(_store.DeleteProject(5));
        Assert.True(_store.LoadProject(5).IsEmpty);
        Assert.True(_store.LoadSeries(5).IsEmpty);
    }

    [Fact]
    public void Negative_ids_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.SeriesPath(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.ProjectPath(-1));
    }
}

// PronunciationHints tests live in PronunciationHintsTests.cs (Core-only mirror,
// see that file's header for why the Gateway project is not referenced yet).