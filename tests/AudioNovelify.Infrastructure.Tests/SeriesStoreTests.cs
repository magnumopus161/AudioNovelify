using AudioNovelify.AnnotationStudio;
using AudioNovelify.Infrastructure.Series;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

public sealed class SeriesStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly SimpleDbContextFactory _factory;

    public SeriesStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "audionovelify-series-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        var dbPath = Path.Combine(_dir, "novel.db");
        var options = SqliteStorageHelper.CreateDbOptions(dbPath);
        _factory = new SimpleDbContextFactory(options);
        NovelDbInitializer.EnsureSchemaAsync(_factory).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }

            Directory.Delete(_dir, true);
        }
    }

    private async Task<int> CreateProjectAsync(string name)
    {
        var store = new ProjectStore(_factory);
        var project = await store.CreateProjectAsync(name);
        return project.Id;
    }

    [Fact]
    public async Task CreateSeries_persists_and_is_idempotent_by_name()
    {
        var store = new SeriesStore(_factory);
        var first = await store.CreateSeriesAsync("Ember Chronicles");
        var second = await store.CreateSeriesAsync("Ember Chronicles");

        Assert.True(first.Id > 0);
        Assert.Equal(first.Id, second.Id);

        var all = await store.ListSeriesAsync();
        Assert.Single(all);
        Assert.Equal("Ember Chronicles", all[0].Name);
    }

    [Fact]
    public async Task CreateSeries_rejects_blank_name()
    {
        var store = new SeriesStore(_factory);
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateSeriesAsync("  "));
    }

    [Fact]
    public async Task Upsert_and_get_series_characters()
    {
        var store = new SeriesStore(_factory);
        var series = await store.CreateSeriesAsync("Ashes");

        await store.UpsertSeriesCharacterAsync(series.Id, "Minh",
            visualDescription: "tall, scarred", voiceJson: "{\"family\":\"v1\"}");
        await store.UpsertSeriesCharacterAsync(series.Id, "Lan",
            visualDescription: "short, sharp-eyed");

        var chars = await store.GetSeriesCharactersAsync(series.Id);
        Assert.Equal(2, chars.Count);

        var minh = chars.First(c => c.Name == "Minh");
        Assert.Equal("tall, scarred", minh.VisualDescription);
        Assert.Equal("{\"family\":\"v1\"}", minh.VoiceJson);
    }

    [Fact]
    public async Task UpsertSeriesCharacter_updates_in_place_case_insensitively()
    {
        var store = new SeriesStore(_factory);
        var series = await store.CreateSeriesAsync("Ashes");

        await store.UpsertSeriesCharacterAsync(series.Id, "Minh", "old desc");
        await store.UpsertSeriesCharacterAsync(series.Id, "minh", "new desc");

        var chars = await store.GetSeriesCharactersAsync(series.Id);
        var single = Assert.Single(chars);
        Assert.Equal("Minh", single.Name);
        Assert.Equal("new desc", single.VisualDescription);
    }

    [Fact]
    public async Task Pronunciation_dictionary_round_trips_inside_voice_json()
    {
        var store = new SeriesStore(_factory);
        var series = await store.CreateSeriesAsync("Ashes");

        await store.UpsertSeriesCharacterAsync(series.Id, "Séphira",
            voiceJson: "{\"family\":\"v1\"}",
            pronunciationJson: "{\"spoken\":\"SEH-fih-rah\"}");

        var chars = await store.GetSeriesCharactersAsync(series.Id);
        var stored = Assert.Single(chars).VoiceJson;
        Assert.Contains("\"family\":\"v1\"", stored);
        Assert.Contains("\"spoken\":\"SEH-fih-rah\"", stored);

        var extracted = SeriesStore.ExtractPronunciationJson(stored);
        Assert.NotNull(extracted);
        Assert.Contains("SEH-fih-rah", extracted!);
    }

    [Fact]
    public async Task RemoveSeriesCharacter_deletes_only_target()
    {
        var store = new SeriesStore(_factory);
        var series = await store.CreateSeriesAsync("Ashes");
        await store.UpsertSeriesCharacterAsync(series.Id, "Minh");
        await store.UpsertSeriesCharacterAsync(series.Id, "Lan");
        var minh = (await store.GetSeriesCharactersAsync(series.Id)).First(c => c.Name == "Minh");

        var removed = await store.RemoveSeriesCharacterAsync(series.Id, minh.Id);

        Assert.True(removed);
        var remaining = await store.GetSeriesCharactersAsync(series.Id);
        var single = Assert.Single(remaining);
        Assert.Equal("Lan", single.Name);
        Assert.False(await store.RemoveSeriesCharacterAsync(series.Id, minh.Id));
    }

    [Fact]
    public async Task Bind_unbind_and_get_project_series()
    {
        var projects = new ProjectStore(_factory);
        var seriesStore = new SeriesStore(_factory);
        var projectId = await CreateProjectAsync("Volume 1");
        var series = await seriesStore.CreateSeriesAsync("Ashes");

        Assert.Null(await seriesStore.GetSeriesForProjectAsync(projectId));

        await seriesStore.BindProjectToSeriesAsync(projectId, series.Id);
        var bound = await seriesStore.GetSeriesForProjectAsync(projectId);
        Assert.NotNull(bound);
        Assert.Equal("Ashes", bound!.Name);

        await seriesStore.UnbindProjectFromSeriesAsync(projectId);
        Assert.Null(await seriesStore.GetSeriesForProjectAsync(projectId));
    }

    [Fact]
    public async Task BindProject_missing_series_throws()
    {
        var seriesStore = new SeriesStore(_factory);
        var projectId = await CreateProjectAsync("Volume 1");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => seriesStore.BindProjectToSeriesAsync(projectId, 9999));
    }

    [Fact]
    public async Task DeleteSeries_clears_project_binding()
    {
        var seriesStore = new SeriesStore(_factory);
        var projectId = await CreateProjectAsync("Volume 1");
        var series = await seriesStore.CreateSeriesAsync("Ashes");
        await seriesStore.BindProjectToSeriesAsync(projectId, series.Id);

        await seriesStore.DeleteSeriesAsync(series.Id);

        Assert.Null(await seriesStore.GetSeriesForProjectAsync(projectId));
        await using var db = _factory.CreateDbContext();
        var project = await db.Projects.AsNoTracking().FirstAsync(p => p.Id == projectId);
        Assert.Null(project.SeriesId);
        Assert.Empty(await db.SeriesCharacters.Where(c => c.SeriesId == series.Id).ToListAsync());
    }

    [Fact]
    public async Task CopySeriesCharacters_to_project_copies_without_overwriting()
    {
        var seriesStore = new SeriesStore(_factory);
        var series = await seriesStore.CreateSeriesAsync("Ashes");
        await seriesStore.UpsertSeriesCharacterAsync(series.Id, "Minh", "tall");
        await seriesStore.UpsertSeriesCharacterAsync(series.Id, "Lan", "sharp");

        var projectId = await CreateProjectAsync("Volume 2");
        // A pre-existing project character with the same name (case-insensitive) is kept.
        await new ProjectStore(_factory).UpsertCharacterAsync(
            projectId, "minh", "custom-voice", "", "", "", "", notes: "keep me");

        var copied = await seriesStore.CopySeriesCharactersToProjectAsync(projectId, series.Id);

        Assert.Single(copied); // only Lan is new; Minh already existed
        Assert.Equal("Lan", copied[0].Name);
        Assert.Equal("sharp", copied[0].Notes);

        var projectChars = await new ProjectStore(_factory).GetCharactersAsync(projectId);
        var existingMinh = projectChars.First(c => c.Name.Equals("Minh", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("custom-voice", existingMinh.Voice);
        Assert.Equal("keep me", existingMinh.Notes);
    }

    [Fact]
    public async Task LintCharacterNames_reports_cross_project_variants()
    {
        var seriesStore = new SeriesStore(_factory);
        var series = await seriesStore.CreateSeriesAsync("Ashes");
        await seriesStore.UpsertSeriesCharacterAsync(series.Id, "Minh");

        var vol1 = await CreateProjectAsync("Volume 1");
        await seriesStore.BindProjectToSeriesAsync(vol1, series.Id);
        await new ProjectStore(_factory).UpsertCharacterAsync(
            vol1, "Minh", "", "", "", "", "", notes: "");

        var vol2 = await CreateProjectAsync("Volume 2");
        await seriesStore.BindProjectToSeriesAsync(vol2, series.Id);
        await new ProjectStore(_factory).UpsertCharacterAsync(
            vol2, "minh", "", "", "", "", "", notes: "");

        var issues = await seriesStore.LintCharacterNamesAsync(series.Id);

        var issue = Assert.Single(issues);
        Assert.Equal(2, issue.Variants.Count);
        Assert.Contains("Minh", issue.Variants);
        Assert.Contains("minh", issue.Variants);
        Assert.Contains(issue.Locations, l => l.Contains("Volume 1"));
        Assert.Contains(issue.Locations, l => l.Contains("Volume 2"));
    }

    [Fact]
    public async Task LintCharacterNames_clean_series_has_no_issues()
    {
        var seriesStore = new SeriesStore(_factory);
        var series = await seriesStore.CreateSeriesAsync("Ashes");
        await seriesStore.UpsertSeriesCharacterAsync(series.Id, "Minh");
        await seriesStore.UpsertSeriesCharacterAsync(series.Id, "Lan");

        var vol1 = await CreateProjectAsync("Volume 1");
        await seriesStore.BindProjectToSeriesAsync(vol1, series.Id);
        await seriesStore.CopySeriesCharactersToProjectAsync(vol1, series.Id);

        var issues = await seriesStore.LintCharacterNamesAsync(series.Id);
        Assert.Empty(issues);
    }
}

public sealed class SeriesMemoryStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly SimpleDbContextFactory _factory;

    public SeriesMemoryStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "audionovelify-series-memory-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        var dbPath = Path.Combine(_dir, "novel.db");
        var options = SqliteStorageHelper.CreateDbOptions(dbPath);
        _factory = new SimpleDbContextFactory(options);
        NovelDbInitializer.EnsureSchemaAsync(_factory).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }

            Directory.Delete(_dir, true);
        }
    }

    private static SceneAnnotation Scene(string summary, params string[] characters) =>
        new(0, [], new SceneMeta("neutral", "", "", characters, null), summary);

    [Fact]
    public async Task Save_then_load_memory_round_trips_accumulator_state()
    {
        var seriesStore = new SeriesStore(_factory);
        var memoryStore = new SeriesMemoryStore(_factory);
        var series = await seriesStore.CreateSeriesAsync("Ashes");

        var accumulator = new SceneSummaryAccumulator();
        accumulator.Absorb(Scene("The tower fell.", "Minh", "Lan"));
        accumulator.Absorb(Scene("They fled north.", "Lan"));

        await memoryStore.SaveMemoryAsync(series.Id, projectId: 0, accumulator);

        var snapshot = await memoryStore.LoadMemoryAsync(series.Id);
        Assert.NotNull(snapshot);
        Assert.Equal(["Scene 1: The tower fell.", "Scene 2: They fled north."], snapshot!.Scenes);
        Assert.Contains("Minh", snapshot.KnownCharacters);
        Assert.Contains("Lan", snapshot.KnownCharacters);
    }

    [Fact]
    public async Task LoadMemory_without_saved_memory_returns_null()
    {
        var seriesStore = new SeriesStore(_factory);
        var memoryStore = new SeriesMemoryStore(_factory);
        var series = await seriesStore.CreateSeriesAsync("Ashes");

        Assert.Null(await memoryStore.LoadMemoryAsync(series.Id));
    }

    [Fact]
    public async Task SaveMemory_unknown_series_throws()
    {
        var memoryStore = new SeriesMemoryStore(_factory);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => memoryStore.SaveMemoryAsync(9999, 0, new SceneSummaryAccumulator()));
    }

    [Fact]
    public async Task SeedAnnotation_restores_state_and_cast_for_bound_project()
    {
        var seriesStore = new SeriesStore(_factory);
        var memoryStore = new SeriesMemoryStore(_factory);
        var projectStore = new ProjectStore(_factory);
        var series = await seriesStore.CreateSeriesAsync("Ashes");

        var vol1 = await projectStore.CreateProjectAsync("Volume 1");
        await seriesStore.BindProjectToSeriesAsync(vol1.Id, series.Id);

        var accumulator = new SceneSummaryAccumulator();
        accumulator.Absorb(Scene("The tower fell.", "Minh", "Lan"));
        await memoryStore.SaveMemoryAsync(series.Id, vol1.Id, accumulator);

        var vol2 = await projectStore.CreateProjectAsync("Volume 2");
        await seriesStore.BindProjectToSeriesAsync(vol2.Id, series.Id);

        var seeded = await memoryStore.SeedAnnotationAsync(vol2.Id);

        Assert.NotNull(seeded);
        Assert.Equal(1, seeded!.SceneCount);
        Assert.Contains("Minh", seeded.KnownCharacters);
        Assert.Contains("Lan", seeded.KnownCharacters);
        Assert.Equal("The tower fell.", seeded.PreviousSceneSummary);

        var chars = await projectStore.GetCharactersAsync(vol2.Id);
        Assert.Contains(chars, c => c.Name == "Minh");
        Assert.Contains(chars, c => c.Name == "Lan");
    }

    [Fact]
    public async Task SeedAnnotation_unbound_project_returns_null()
    {
        var projectStore = new ProjectStore(_factory);
        var memoryStore = new SeriesMemoryStore(_factory);
        var vol = await projectStore.CreateProjectAsync("Standalone");

        Assert.Null(await memoryStore.SeedAnnotationAsync(vol.Id));
    }

    [Fact]
    public async Task SeedAnnotation_without_stored_memory_returns_null()
    {
        var seriesStore = new SeriesStore(_factory);
        var memoryStore = new SeriesMemoryStore(_factory);
        var projectStore = new ProjectStore(_factory);
        var series = await seriesStore.CreateSeriesAsync("Ashes");
        var vol = await projectStore.CreateProjectAsync("Volume 1");
        await seriesStore.BindProjectToSeriesAsync(vol.Id, series.Id);

        Assert.Null(await memoryStore.SeedAnnotationAsync(vol.Id));
    }

    [Fact]
    public async Task Seeded_cast_is_add_only_existing_settings_survive()
    {
        var seriesStore = new SeriesStore(_factory);
        var memoryStore = new SeriesMemoryStore(_factory);
        var projectStore = new ProjectStore(_factory);
        var series = await seriesStore.CreateSeriesAsync("Ashes");

        var vol1 = await projectStore.CreateProjectAsync("Volume 1");
        await seriesStore.BindProjectToSeriesAsync(vol1.Id, series.Id);
        var accumulator = new SceneSummaryAccumulator();
        accumulator.Absorb(Scene("The tower fell.", "Minh"));
        await memoryStore.SaveMemoryAsync(series.Id, vol1.Id, accumulator);

        var vol2 = await projectStore.CreateProjectAsync("Volume 2");
        await seriesStore.BindProjectToSeriesAsync(vol2.Id, series.Id);
        await projectStore.UpsertCharacterAsync(vol2.Id, "Minh", "custom-voice", "", "", "", "");

        await memoryStore.SeedAnnotationAsync(vol2.Id);

        var chars = await projectStore.GetCharactersAsync(vol2.Id);
        var minh = Assert.Single(chars.Where(c => c.Name == "Minh"));
        Assert.Equal("custom-voice", minh.Voice);
    }
}