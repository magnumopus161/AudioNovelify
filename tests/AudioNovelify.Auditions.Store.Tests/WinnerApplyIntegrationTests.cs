using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Auditions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.Auditions.Store.Tests;

/// <summary>
/// End-to-end winner apply: AuditionGridStore -> ProjectStore-backed character accessor
/// -> UpsertCharacterAsync, proving the wiring seam works against the real store.
/// </summary>
public class WinnerApplyIntegrationTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbPath;

    public WinnerApplyIntegrationTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "anv-audition-int", id);
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "test.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private IDbContextFactory<NovelDbContext> CreateFactory()
    {
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options;
        return new SimpleDbContextFactory(options);
    }

    /// <summary>
    /// Production-shaped accessor: read-modify-write around ProjectStore.UpsertCharacterAsync
    /// (which overwrites every field), changing only Voice.
    /// </summary>
    private sealed class ProjectStoreCharacterAccessor(ProjectStore projects) : ICharacterVoiceAccessor
    {
        public async Task<CharacterVoiceInfo?> GetCharacterAsync(
            int projectId, string characterName, CancellationToken ct = default)
        {
            var chars = await projects.GetCharactersAsync(projectId, ct);
            var match = chars.FirstOrDefault(c =>
                string.Equals(c.Name, characterName, StringComparison.OrdinalIgnoreCase));
            return match is null ? null : new CharacterVoiceInfo(match.Name, match.Voice);
        }

        public async Task SetCharacterVoiceAsync(
            int projectId, string characterName, string newVoice, CancellationToken ct = default)
        {
            var chars = await projects.GetCharactersAsync(projectId, ct);
            var match = chars.FirstOrDefault(c =>
                string.Equals(c.Name, characterName, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Character '{characterName}' not found.");

            await projects.UpsertCharacterAsync(
                projectId,
                match.Name,
                newVoice,
                match.AliasOf,
                match.PersonaDescription,
                match.SampleText,
                match.ReferenceWavPath,
                match.Notes,
                ct);
        }
    }

    private const string GoodSample = "the quick brown fox jumps over the lazy dog near the river bank today";

    [Fact]
    public async Task ApplyWinner_updates_real_character_voice_and_preserves_other_fields()
    {
        var factory = CreateFactory();
        await NovelDbInitializer.EnsureSchemaAsync(factory);

        var projects = new ProjectStore(factory);
        var project = await projects.CreateProjectAsync("Casting test");

        await projects.UpsertCharacterAsync(
            project.Id, "narrator", "old-voice", "", "A warm narrator.", "some sample", "wav/ref.wav", "notes here");

        var store = new AuditionGridStore(_root);
        store.Save(project.Id, "grid-one", new AuditionGrid
        {
            Name = "narrator casting",
            CharacterName = "narrator",
            SampleText = GoodSample,
            Cells =
            {
                AuditionCell.Create("v-low", "wav/low.wav", 2),
                AuditionCell.Create("v-best", "wav/best.wav", 5, "perfect"),
            },
        });

        var accessor = new ProjectStoreCharacterAccessor(projects);
        var result = await store.ApplyWinnerAsync(project.Id, "grid-one", accessor);

        Assert.True(result.Applied);
        Assert.Equal("v-best", result.VoiceId);
        Assert.Equal("old-voice", result.PreviousVoice);

        var chars = await projects.GetCharactersAsync(project.Id);
        var narrator = chars.Single(c => c.Name == "narrator");
        Assert.Equal("v-best", narrator.Voice);
        // Every other field survived the upsert round-trip.
        Assert.Equal("A warm narrator.", narrator.PersonaDescription);
        Assert.Equal("wav/ref.wav", narrator.ReferenceWavPath);
        Assert.Equal("notes here", narrator.Notes);
        Assert.Equal("some sample", narrator.SampleText);
    }

    [Fact]
    public async Task ApplyWinner_missing_character_is_reported_not_thrown()
    {
        var factory = CreateFactory();
        await NovelDbInitializer.EnsureSchemaAsync(factory);
        var projects = new ProjectStore(factory);
        var project = await projects.CreateProjectAsync("Casting test 2");

        var store = new AuditionGridStore(_root);
        store.Save(project.Id, "grid-one", new AuditionGrid
        {
            Name = "g",
            CharacterName = "ghost",
            SampleText = GoodSample,
            Cells = { AuditionCell.Create("v", "wav/v.wav", 5) },
        });

        var result = await store.ApplyWinnerAsync(
            project.Id, "grid-one", new ProjectStoreCharacterAccessor(projects));

        Assert.False(result.Applied);
        Assert.Contains("not found", result.Reason, StringComparison.OrdinalIgnoreCase);
    }
}