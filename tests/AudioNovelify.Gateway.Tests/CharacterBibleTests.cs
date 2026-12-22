using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class CharacterBibleTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(), "an-bible-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CharacterBible SampleBible() => new()
    {
        SeriesId = 7,
        ProjectId = 42,
        SourceLanguage = "zh",
        TargetLanguage = "en",
        Honorifics = HonorificPolicy.GlossOnce,
        StyleNotes = "Light, brisk narrative voice.",
        Characters =
        {
            new CharacterBibleEntry
            {
                Name = "林月",
                TargetName = "Lin Yue",
                ForbiddenVariants = { "林姑娘", "阿月" },
            },
            new CharacterBibleEntry { Name = "陈默", TargetName = "Chen Mo" },
            new CharacterBibleEntry { Name = "NoTarget" },
        },
        Glossary =
        {
            new CharacterBibleGlossaryTerm { Term = "灵气", Translation = "spirit energy" },
        },
    };

    [Fact]
    public void RoundTrip_preserves_all_fields()
    {
        var bible = SampleBible();
        var restored = CharacterBible.Parse(bible.ToJson());

        Assert.Equal(7, restored.SeriesId);
        Assert.Equal(42, restored.ProjectId);
        Assert.Equal("zh", restored.SourceLanguage);
        Assert.Equal("en", restored.TargetLanguage);
        Assert.Equal(HonorificPolicy.GlossOnce, restored.Honorifics);
        Assert.Equal("Light, brisk narrative voice.", restored.StyleNotes);
        Assert.Equal(3, restored.Characters.Count);
        Assert.Equal("林月", restored.Characters[0].Name);
        Assert.Equal("Lin Yue", restored.Characters[0].TargetName);
        Assert.Equal(["林姑娘", "阿月"], restored.Characters[0].ForbiddenVariants);
        Assert.Single(restored.Glossary);
        Assert.Equal("灵气", restored.Glossary[0].Term);
        Assert.Equal("spirit energy", restored.Glossary[0].Translation);
    }

    [Fact]
    public void FileStore_round_trips_bible()
    {
        var store = new CharacterBibleStore(_tempDir);
        store.Save(SampleBible(), 42);

        var loaded = store.Load(42);
        Assert.Equal("en", loaded.TargetLanguage);
        Assert.Equal("Lin Yue", loaded.Characters[0].TargetName);
        Assert.Equal(HonorificPolicy.GlossOnce, loaded.Honorifics);
    }

    [Fact]
    public void Load_missing_file_returns_empty_bible()
    {
        var store = new CharacterBibleStore(_tempDir);
        var loaded = store.Load(99);
        Assert.Empty(loaded.Characters);
        Assert.Empty(loaded.Glossary);
        Assert.Equal(HonorificPolicy.Keep, loaded.Honorifics);
    }

    [Fact]
    public void Parse_corrupt_json_returns_empty_bible_instead_of_throwing()
    {
        var bible = CharacterBible.Parse("{ not valid json !!!");
        Assert.Empty(bible.Characters);
        Assert.Equal(HonorificPolicy.Keep, bible.Honorifics);
    }

    [Fact]
    public void Parse_partial_json_uses_defaults_for_missing_fields()
    {
        var bible = CharacterBible.Parse("""{"characters":[{"name":"Alice"}],"glossary":[{}]}""");
        Assert.Single(bible.Characters);
        Assert.Equal("Alice", bible.Characters[0].Name);
        Assert.Equal("", bible.Characters[0].TargetName);
        Assert.Empty(bible.Glossary);
        Assert.Equal(HonorificPolicy.Keep, bible.Honorifics);
        Assert.Null(bible.ProjectId);
    }

    [Fact]
    public void Parse_invalid_honorific_policy_falls_back_to_keep()
    {
        var bible = CharacterBible.Parse("""{"honorifics":"banana"}""");
        Assert.Equal(HonorificPolicy.Keep, bible.Honorifics);
    }

    [Fact]
    public void LookupTargetName_is_case_insensitive_and_safe()
    {
        var bible = SampleBible();
        Assert.Equal("Lin Yue", bible.LookupTargetName("林月"));
        // Lookup matches the canonical source name, not the target rendering.
        Assert.Equal("Chen Mo", bible.LookupTargetName("陈默"));
        Assert.Equal("Chen Mo", bible.LookupTargetName(" 陈默 "));
        Assert.Null(bible.LookupTargetName("NoTarget"));
        Assert.Null(bible.LookupTargetName(null));
        Assert.Null(bible.LookupTargetName("  "));
        Assert.Null(bible.LookupTargetName("Unknown"));
    }

    [Fact]
    public void SourceFormsFor_includes_variants_only_when_mapped()
    {
        var bible = SampleBible();
        Assert.Equal(["林月", "林姑娘", "阿月"], bible.SourceFormsFor("林月"));
        Assert.Equal(["陈默"], bible.SourceFormsFor("陈默"));
        Assert.Empty(bible.SourceFormsFor("NoTarget"));
        Assert.Empty(bible.SourceFormsFor(null));
    }

    [Fact]
    public void BiblePath_rejects_non_positive_ids()
    {
        var store = new CharacterBibleStore(_tempDir);
        Assert.Equal(Path.Combine(_tempDir, "42.bible.json"), store.BiblePath(42));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.BiblePath(0));
    }
}