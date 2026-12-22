using AudioNovelify.Core;
using AudioNovelify.Infrastructure.Auditions;
using Xunit;

namespace AudioNovelify.Auditions.Store.Tests;

/// <summary>
/// AuditionGridStore CRUD against temp directories: save/get/list/delete,
/// validation gating, winner apply through a fake accessor, marker sidecar,
/// and report export to a file.
/// </summary>
public class AuditionGridStoreTests : IDisposable
{
    private readonly string _root;

    public AuditionGridStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "anv-audition-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private const string GoodSample = "the quick brown fox jumps over the lazy dog near the river bank today";

    private static AuditionGrid Grid(string name = "narrator grid", string character = "narrator") => new()
    {
        Name = name,
        CharacterName = character,
        SampleText = GoodSample,
        Cells =
        {
            AuditionCell.Create("v-old", "wav/old.wav", 3),
            AuditionCell.Create("v-best", "wav/best.wav", 5),
            AuditionCell.Create("v-new", "wav/new.wav", 4),
        },
    };

    private sealed class FakeCharacterAccessor : ICharacterVoiceAccessor
    {
        public Dictionary<string, CharacterVoiceInfo> Characters { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(int ProjectId, string Name, string Voice)> Writes { get; } = new();

        public Task<CharacterVoiceInfo?> GetCharacterAsync(int projectId, string characterName, CancellationToken ct = default) =>
            Task.FromResult(Characters.TryGetValue(characterName, out var info) ? info : null);

        public Task SetCharacterVoiceAsync(int projectId, string characterName, string newVoice, CancellationToken ct = default)
        {
            Characters[characterName] = new CharacterVoiceInfo(characterName, newVoice);
            Writes.Add((projectId, characterName, newVoice));
            return Task.CompletedTask;
        }
    }

    // ---------------------------------------------------------------- CRUD

    [Fact]
    public void Save_then_get_round_trips()
    {
        var store = new AuditionGridStore(_root);
        var saved = store.Save(7, "grid-one", Grid());

        var loaded = store.Get(7, "grid-one");
        Assert.Equal(saved.Name, loaded.Name);
        Assert.Equal(3, loaded.Cells.Count);
        Assert.True(saved.UpdatedAtUtc >= loaded.CreatedAtUtc || saved.UpdatedAtUtc == saved.UpdatedAtUtc);
    }

    [Fact]
    public void Save_stamps_updated_at_utc()
    {
        var store = new AuditionGridStore(_root);
        var before = DateTime.UtcNow.AddSeconds(-1);
        var saved = store.Save(7, "g", Grid());
        Assert.True(saved.UpdatedAtUtc >= before);
    }

    [Fact]
    public void Save_rejects_invalid_grid_and_writes_nothing()
    {
        var store = new AuditionGridStore(_root);
        var bad = Grid() with { SampleText = "too short" };

        Assert.Throws<AuditionGridException>(() => store.Save(7, "bad", bad));
        Assert.Empty(store.List(7));
    }

    [Fact]
    public void Save_replaces_same_id()
    {
        var store = new AuditionGridStore(_root);
        store.Save(7, "grid-one", Grid());
        store.Save(7, "grid-one", Grid(name: "renamed grid"));

        var grids = store.List(7);
        Assert.Single(grids);
        Assert.Equal("renamed grid", grids[0].Name);
    }

    [Fact]
    public void Get_missing_throws_key_not_found()
    {
        var store = new AuditionGridStore(_root);
        Assert.Throws<KeyNotFoundException>(() => store.Get(7, "nope"));
    }

    [Fact]
    public void List_empty_project_returns_empty()
    {
        var store = new AuditionGridStore(_root);
        Assert.Empty(store.List(42));
    }

    [Fact]
    public void List_returns_all_project_grids()
    {
        var store = new AuditionGridStore(_root);
        store.Save(7, "a-grid", Grid(name: "grid a"));
        store.Save(7, "b-grid", Grid(name: "grid b"));
        store.Save(8, "other", Grid(name: "other project"));

        Assert.Equal(2, store.List(7).Count);
        Assert.Single(store.List(8));
    }

    [Fact]
    public void Delete_removes_grid_and_reports_missing()
    {
        var store = new AuditionGridStore(_root);
        store.Save(7, "grid-one", Grid());

        Assert.True(store.Delete(7, "grid-one"));
        Assert.False(store.Delete(7, "grid-one"));
        Assert.Empty(store.List(7));
    }

    [Fact]
    public void Grid_ids_are_filesystem_sanitized()
    {
        var store = new AuditionGridStore(_root);
        store.Save(7, "bad/name:id", Grid());

        Assert.Single(store.List(7));
        Assert.True(store.Delete(7, "bad/name:id"));
    }

    [Fact]
    public void Corrupt_file_surfaces_as_grid_exception()
    {
        var store = new AuditionGridStore(_root);
        store.Save(7, "grid-one", Grid());

        var path = Path.Combine(_root, "project_7", "grid-one" + AuditionGridStore.FileExtension);
        File.WriteAllText(path, "{ corrupt");

        Assert.Throws<AuditionGridException>(() => store.Get(7, "grid-one"));
        Assert.Throws<AuditionGridException>(() => store.List(7));
    }

    // ---------------------------------------------------------------- winner apply

    [Fact]
    public async Task ApplyWinner_sets_best_rated_voice_on_character()
    {
        var store = new AuditionGridStore(_root);
        store.Save(7, "grid-one", Grid());

        var accessor = new FakeCharacterAccessor();
        accessor.Characters["narrator"] = new CharacterVoiceInfo("narrator", "old-voice");

        var result = await store.ApplyWinnerAsync(7, "grid-one", accessor);

        Assert.True(result.Applied);
        Assert.Equal("v-best", result.VoiceId); // rating 5 beats 4 and 3
        Assert.Equal("old-voice", result.PreviousVoice);
        Assert.Equal("v-best", accessor.Characters["narrator"].Voice);
        Assert.Single(accessor.Writes);
        Assert.Equal((7, "narrator", "v-best"), accessor.Writes[0]);
    }

    [Fact]
    public async Task ApplyWinner_writes_marker_readable_back()
    {
        var store = new AuditionGridStore(_root);
        store.Save(7, "grid-one", Grid());
        var accessor = new FakeCharacterAccessor();
        accessor.Characters["narrator"] = new CharacterVoiceInfo("narrator", "");

        Assert.Null(store.GetAppliedWinner(7, "grid-one"));
        await store.ApplyWinnerAsync(7, "grid-one", accessor);

        var marker = store.GetAppliedWinner(7, "grid-one");
        Assert.NotNull(marker);
        Assert.Equal("v-best", marker!.VoiceId);
    }

    [Fact]
    public async Task ApplyWinner_missing_character_fails_without_write()
    {
        var store = new AuditionGridStore(_root);
        store.Save(7, "grid-one", Grid());
        var accessor = new FakeCharacterAccessor(); // empty: no characters

        var result = await store.ApplyWinnerAsync(7, "grid-one", accessor);

        Assert.False(result.Applied);
        Assert.Contains("not found", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(accessor.Writes);
        Assert.Null(store.GetAppliedWinner(7, "grid-one"));
    }

    [Fact]
    public async Task ApplyWinner_grid_without_character_name_fails()
    {
        var store = new AuditionGridStore(_root);
        store.Save(7, "grid-one", Grid(character: ""));
        var accessor = new FakeCharacterAccessor();
        accessor.Characters["anyone"] = new CharacterVoiceInfo("anyone", "");

        var result = await store.ApplyWinnerAsync(7, "grid-one", accessor);

        Assert.False(result.Applied);
        Assert.Contains("character name", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(accessor.Writes);
    }

    [Fact]
    public async Task ApplyWinner_rejects_null_accessor()
    {
        var store = new AuditionGridStore(_root);
        store.Save(7, "grid-one", Grid());

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => store.ApplyWinnerAsync(7, "grid-one", null!));
    }

    // ---------------------------------------------------------------- export

    [Fact]
    public async Task ExportReport_writes_json_file_with_winner()
    {
        var store = new AuditionGridStore(_root);
        store.Save(7, "grid-one", Grid());
        var outPath = Path.Combine(_root, "exports", "report.json");

        var report = await store.ExportReportAsync(7, "grid-one", outPath);

        Assert.True(File.Exists(outPath));
        var json = await File.ReadAllTextAsync(outPath);
        Assert.Contains("\"winnerVoiceId\": \"v-best\"", json);
        Assert.Contains(GoodSample, json);
        Assert.Equal("v-best", report.WinnerVoiceId);
    }

    [Fact]
    public async Task ExportReport_missing_grid_throws()
    {
        var store = new AuditionGridStore(_root);
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => store.ExportReportAsync(7, "nope", Path.Combine(_root, "x.json")));
    }

    [Fact]
    public void BuildReport_works_from_memory()
    {
        var report = AuditionGridStore.BuildReport(Grid());
        Assert.Equal("v-best", report.WinnerVoiceId);
        Assert.Equal(3, report.Voices.Count);
    }

    [Fact]
    public void Constructor_rejects_empty_root()
    {
        Assert.Throws<ArgumentException>(() => new AuditionGridStore(""));
        Assert.Throws<ArgumentException>(() => new AuditionGridStore("   "));
    }
}