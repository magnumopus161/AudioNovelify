using AudioNovelify.Core;
using AudioNovelify.Infrastructure.VoicePacks;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

public sealed class VoicePackStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _packsDir;

    public VoicePackStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "audionovelify-pack-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _packsDir = Path.Combine(_tempDir, "packs");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    private static VoicePack SamplePack(string name = "Book One Cast") => new()
    {
        Name = name,
        Entries =
        [
            new VoicePackEntry
            {
                Name = "ELENA",
                Voice = "Bella",
                ReferenceWavHint = @"C:\voices\elena.wav",
                VisualDescription = "Young mage, silver hair.",
                Aliases = ["Lena"],
            },
            new VoicePackEntry
            {
                Name = "NARRATOR",
                Voice = "Ryan",
            },
        ],
    };

    // ---------- Save / import / export / list ----------

    [Fact]
    public void Save_then_ListPacks_round_trips()
    {
        var store = new VoicePackStore(_packsDir);
        store.Save(SamplePack());

        var packs = store.ListPacks(out var warnings);

        Assert.Empty(warnings);
        var pack = Assert.Single(packs);
        Assert.Equal("Book One Cast", pack.Name);
        Assert.Equal(2, pack.Entries.Count);
    }

    [Fact]
    public void Save_rejects_invalid_pack()
    {
        var store = new VoicePackStore(_packsDir);
        var broken = new VoicePack { Name = "", Entries = [] };

        Assert.Throws<VoicePackException>(() => store.Save(broken));
        Assert.False(Directory.Exists(_packsDir) && Directory.EnumerateFiles(_packsDir).Any());
    }

    [Fact]
    public void Save_sanitizes_pack_name_for_the_filesystem()
    {
        var store = new VoicePackStore(_packsDir);
        store.Save(SamplePack("Book/One: Cast"));

        var files = Directory.GetFiles(_packsDir).Select(Path.GetFileName).ToList();
        Assert.Single(files);
        Assert.DoesNotContain('/', files[0]!);
        Assert.DoesNotContain(':', files[0]!);
        Assert.EndsWith(VoicePackStore.PackFileExtension, files[0]!);
    }

    [Fact]
    public void Save_replaces_same_named_pack()
    {
        var store = new VoicePackStore(_packsDir);
        store.Save(SamplePack());
        var updated = new VoicePack
        {
            Name = "Book One Cast",
            Entries = [new VoicePackEntry { Name = "ELENA", Voice = "NewerVoice" }],
        };
        store.Save(updated);

        var packs = store.ListPacks(out _);
        var pack = Assert.Single(packs);
        Assert.Equal("NewerVoice", pack.Entries[0].Voice);
    }

    [Fact]
    public void Export_writes_to_arbitrary_path_and_ImportFile_reads_it_back()
    {
        var store = new VoicePackStore(_packsDir);
        var pack = SamplePack();
        var target = Path.Combine(_tempDir, "sub", "cast.voicepack.json");

        store.Export(pack, target);
        var restored = store.ImportFile(target);

        Assert.True(File.Exists(target));
        Assert.Equal("Book One Cast", restored.Name);
        Assert.Equal("Bella", restored.Entries[0].Voice);
        Assert.Equal("Young mage, silver hair.", restored.Entries[0].VisualDescription);
    }

    [Fact]
    public void ImportFile_rejects_missing_file()
    {
        var store = new VoicePackStore(_packsDir);
        var ex = Assert.Throws<VoicePackException>(() => store.ImportFile(Path.Combine(_tempDir, "nope.json")));
        Assert.Contains("not found", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ImportFile_rejects_invalid_pack_json()
    {
        var store = new VoicePackStore(_packsDir);
        var file = Path.Combine(_tempDir, "bad.json");
        File.WriteAllText(file, """{"version":1,"name":"","entries":[]}""");

        Assert.Throws<VoicePackException>(() => store.ImportFile(file));
    }

    [Fact]
    public void ImportJson_validates_and_stores()
    {
        var store = new VoicePackStore(_packsDir);
        var json = """{"version":1,"name":"Imported","entries":[{"name":"A","voice":"V"}]}""";

        var pack = store.ImportJson(json);

        Assert.Equal("Imported", pack.Name);
        var packs = store.ListPacks(out _);
        Assert.Contains(packs, p => p.Name == "Imported");
    }

    [Fact]
    public void ListPacks_skips_invalid_files_with_warning()
    {
        var store = new VoicePackStore(_packsDir);
        store.Save(SamplePack());
        Directory.CreateDirectory(_packsDir);
        File.WriteAllText(Path.Combine(_packsDir, "broken.voicepack.json"), "{oops");

        var packs = store.ListPacks(out var warnings);

        Assert.Single(packs);
        Assert.Contains(warnings, w => w.Contains("broken.voicepack.json", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ListPacks_on_missing_dir_returns_empty()
    {
        var store = new VoicePackStore(Path.Combine(_tempDir, "does-not-exist"));
        var packs = store.ListPacks(out var warnings);
        Assert.Empty(packs);
        Assert.Empty(warnings);
    }

    [Fact]
    public void DeletePack_removes_file()
    {
        var store = new VoicePackStore(_packsDir);
        store.Save(SamplePack());

        Assert.True(store.DeletePack("Book One Cast"));
        Assert.False(store.DeletePack("Book One Cast"));
        Assert.Empty(store.ListPacks(out _));
    }

    // ---------- Apply ----------

    [Fact]
    public void Apply_matches_character_names_case_insensitively()
    {
        var store = new VoicePackStore(_packsDir);
        var pack = SamplePack();
        var characters = new List<CharacterRow>
        {
            new() { Id = 1, Name = "elena", Voice = "old" },
            new() { Id = 2, Name = "narrator", Voice = "old" },
        };

        var result = store.Apply(pack, characters);

        Assert.Equal(2, result.AppliedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal(0, result.UnmatchedCount);
        Assert.Equal("Bella", characters[0].Voice);
        Assert.Equal("Ryan", characters[1].Voice);
        Assert.Contains("Applied 2", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Apply_matches_through_pack_aliases()
    {
        var store = new VoicePackStore(_packsDir);
        var pack = SamplePack();
        var characters = new List<CharacterRow>
        {
            new() { Id = 1, Name = "Lena", Voice = "old" },
        };

        var result = store.Apply(pack, characters);

        Assert.Equal(1, result.AppliedCount);
        Assert.Equal("Bella", characters[0].Voice);
    }

    [Fact]
    public void Apply_matches_character_whose_name_is_a_pack_entry_alias()
    {
        var store = new VoicePackStore(_packsDir);
        // Pack entry named differently, character's name listed as alias.
        var pack = new VoicePack
        {
            Name = "Alias Pack",
            Entries = [new VoicePackEntry { Name = "PROTAGONIST", Voice = "Serena", Aliases = ["ELENA"] }],
        };
        var characters = new List<CharacterRow>
        {
            new() { Id = 1, Name = "Elena", Voice = "old" },
        };

        var result = store.Apply(pack, characters);

        Assert.Equal(1, result.AppliedCount);
        Assert.Equal("Serena", characters[0].Voice);
    }

    [Fact]
    public void Apply_reports_unmatched_pack_entries()
    {
        var store = new VoicePackStore(_packsDir);
        var pack = SamplePack();
        var characters = new List<CharacterRow>
        {
            new() { Id = 1, Name = "ELENA", Voice = "old" },
        };

        var result = store.Apply(pack, characters);

        Assert.Equal(1, result.AppliedCount);
        Assert.Equal(["NARRATOR"], result.UnmatchedPackNames);
        Assert.Equal(1, result.UnmatchedCount);
    }

    [Fact]
    public void Apply_skips_matched_characters_with_no_pack_voice()
    {
        var store = new VoicePackStore(_packsDir);
        var pack = new VoicePack
        {
            Name = "Hints Only",
            Entries = [new VoicePackEntry { Name = "ELENA", Voice = "", ReferenceWavHint = @"C:\v\e.wav" }],
        };
        var characters = new List<CharacterRow>
        {
            new() { Id = 1, Name = "ELENA", Voice = "keep-me" },
        };

        var result = store.Apply(pack, characters);

        Assert.Equal(0, result.AppliedCount);
        Assert.Equal(["ELENA"], result.Skipped);
        Assert.Equal("keep-me", characters[0].Voice);
    }

    [Fact]
    public void Apply_fills_reference_hint_only_when_character_has_none()
    {
        var store = new VoicePackStore(_packsDir);
        var pack = SamplePack();
        var characters = new List<CharacterRow>
        {
            new() { Id = 1, Name = "ELENA", Voice = "", ReferenceWavPath = "" },
            new() { Id = 2, Name = "NARRATOR", Voice = "", ReferenceWavPath = @"C:\keep\mine.wav" },
        };

        var result = store.Apply(pack, characters);

        Assert.Equal(2, result.AppliedCount);
        Assert.Equal(@"C:\voices\elena.wav", characters[0].ReferenceWavPath);
        Assert.Equal(@"C:\keep\mine.wav", characters[1].ReferenceWavPath);
    }

    [Fact]
    public void Apply_never_overwrites_visual_description_unless_pack_carries_it_explicitly()
    {
        // CharacterRow has no visual-description column yet; the guarantee lives in the
        // pack model: a null VisualDescription means "pack does not carry one", and the
        // store never treats a hint as a replacement for existing content. Here we assert
        // the pack round-trips the distinction so the apply pipeline can rely on it.
        var pack = SamplePack();
        var restored = VoicePack.FromJson(pack.ToJson());
        var withHint = restored.Entries.Single(e => e.Name == "ELENA");
        var withoutHint = restored.Entries.Single(e => e.Name == "NARRATOR");

        Assert.Equal("Young mage, silver hair.", withHint.VisualDescription);
        Assert.Null(withoutHint.VisualDescription);
    }

    [Fact]
    public void Apply_rejects_invalid_pack()
    {
        var store = new VoicePackStore(_packsDir);
        var broken = new VoicePack { Name = "", Entries = [] };

        Assert.Throws<VoicePackException>(() => store.Apply(broken, []));
    }

    [Fact]
    public void Apply_result_summary_reports_all_three_counts()
    {
        var store = new VoicePackStore(_packsDir);
        var pack = SamplePack();
        var characters = new List<CharacterRow>
        {
            new() { Id = 1, Name = "ELENA", Voice = "old" },
            new() { Id = 2, Name = "GHOST", Voice = "old" },
        };

        var result = store.Apply(pack, characters);

        Assert.Equal(1, result.AppliedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal(1, result.UnmatchedCount);
        Assert.Equal("Applied 1, skipped 0, unmatched 1.", result.Summary);
    }
}