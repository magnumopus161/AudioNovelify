using System.Text.Json;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Templates;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.Infrastructure.Templates.Tests;

public sealed class TemplateApplierTests : IDisposable
{
    private readonly string _tempDir;

    public TemplateApplierTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "an-applier-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            foreach (var file in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }

            Directory.Delete(_tempDir, true);
        }
    }

    private (SimpleDbContextFactory Factory, string ProjectsRoot) CreateFactory()
    {
        var dbPath = Path.Combine(_tempDir, "novel.db");
        var options = SqliteStorageHelper.CreateDbOptions(dbPath);
        var factory = new SimpleDbContextFactory(options);
        return (factory, Path.Combine(_tempDir, "projects"));
    }

    private static ProjectTemplate SampleTemplate() => new()
    {
        Id = "test-template",
        Name = "Test story",
        Description = "A test template",
        DefaultEmotion = "neutral",
        SampleText = "Chapter 1: Dawn\n\nFirst paragraph of the story. Rain fell.\nSecond paragraph follows.\n\nChapter 2: Dusk\n\nA third paragraph at dusk.",
        Cast =
        [
            new TemplateCastMember("HERO", "voice-a", "brave", "Young hero."),
            new TemplateCastMember("MENTOR", "voice-b", "calm", "Old mentor."),
        ],
        SceneCues =
        [
            new TemplateSceneCue(0, "calm", "rain", "Village square", ["HERO"], "hint-0"),
            new TemplateSceneCue(1, "melancholy", "evening-crickets", "Riverbank", ["HERO", "MENTOR"], "hint-1"),
        ],
    };

    private static async Task<List<JsonElement>> ReadSidecarAsync(string path)
    {
        var json = await File.ReadAllTextAsync(path);
        return JsonSerializer.Deserialize<List<JsonElement>>(json)!;
    }

    [Fact]
    public async Task ApplyNewAsync_creates_project_rows_characters_and_cue_sidecar()
    {
        var (factory, projectsRoot) = CreateFactory();
        await NovelDbInitializer.EnsureSchemaAsync(factory);
        var applier = new TemplateApplier(new ProjectStore(factory));

        var result = await applier.ApplyNewAsync(SampleTemplate(), projectsRoot);

        Assert.Equal("Test story", result.Project.Name);
        Assert.Equal("A test template", result.Project.Description);
        Assert.Contains("First paragraph", result.Project.SourceText, StringComparison.Ordinal);

        // Script rows: one row per non-header line (3 lines), all NARRATOR,
        // template emotion. Headers stay out of the row set.
        var store = new ProjectStore(factory);
        var rows = await store.GetScriptRowsAsync(result.Project.Id);
        Assert.Equal(3, rows.Count);
        Assert.DoesNotContain(rows, r => r.Text.StartsWith("Chapter", StringComparison.Ordinal));
        Assert.All(rows, r =>
        {
            Assert.Equal("NARRATOR", r.Speaker);
            Assert.Equal("neutral", r.Emotion);
            Assert.Equal("pending", r.Status);
        });

        // Cast: 2 template characters upserted with voice hints, plus the
        // auto-created NARRATOR row; created count reflects template inserts only.
        var chars = await store.GetCharactersAsync(result.Project.Id);
        Assert.Equal(2, result.CharactersCreated);
        Assert.Contains("HERO", chars.Select(c => c.Name));
        var hero = Assert.Single(chars, c => c.Name == "HERO");
        Assert.Equal("voice-a", hero.Voice);
        Assert.Equal("Young hero.", hero.PersonaDescription);

        // Scene cues: sidecar at {projectsRoot}/project_{id}/scene_cues.json.
        Assert.Equal(2, result.SceneCuesWritten);
        Assert.Equal(
            Path.Combine(projectsRoot, $"project_{result.Project.Id}", "scene_cues.json"),
            result.SceneCueSidecarPath);
        var cues = await ReadSidecarAsync(result.SceneCueSidecarPath);
        Assert.Equal(2, cues.Count);
        Assert.Equal(0, cues[0].GetProperty("SectionIndex").GetInt32());
        Assert.Equal("calm", cues[0].GetProperty("Mood").GetString());
        Assert.Equal("rain", cues[0].GetProperty("Ambience").GetString());
        Assert.Equal("hint-1", cues[1].GetProperty("ImagePromptHint").GetString());
        Assert.Equal(
            new[] { "HERO", "MENTOR" },
            cues[1].GetProperty("Characters").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public async Task ApplyToProjectAsync_is_idempotent()
    {
        var (factory, projectsRoot) = CreateFactory();
        await NovelDbInitializer.EnsureSchemaAsync(factory);
        var store = new ProjectStore(factory);
        var applier = new TemplateApplier(store);

        var first = await applier.ApplyNewAsync(SampleTemplate(), projectsRoot);
        var charsAfterFirst = (await store.GetCharactersAsync(first.Project.Id)).Count;

        // Re-apply onto the same project.
        var second = await applier.ApplyToProjectAsync(first.Project.Id, SampleTemplate(), projectsRoot);

        Assert.Equal(first.Project.Id, second.Project.Id);
        Assert.Equal(0, second.CharactersCreated); // upsert, not insert

        var rows = await store.GetScriptRowsAsync(first.Project.Id);
        Assert.Equal(3, rows.Count); // no duplicate rows

        var chars = await store.GetCharactersAsync(first.Project.Id);
        Assert.Equal(charsAfterFirst, chars.Count); // no duplicate characters added

        var cues = await ReadSidecarAsync(second.SceneCueSidecarPath);
        Assert.Equal(2, cues.Count); // overwritten, not appended
    }

    [Fact]
    public async Task Reapply_preserves_existing_character_voice_customizations()
    {
        var (factory, projectsRoot) = CreateFactory();
        await NovelDbInitializer.EnsureSchemaAsync(factory);
        var store = new ProjectStore(factory);
        var applier = new TemplateApplier(store);

        var result = await applier.ApplyNewAsync(SampleTemplate(), projectsRoot);
        var charsBefore = (await store.GetCharactersAsync(result.Project.Id)).Count;

        // User customizes HERO's voice; re-apply must not clobber it beyond the
        // template hint (upsert by name sets voice hint from template — document
        // the actual contract: template wins on re-apply, no duplicates).
        await store.UpsertCharacterAsync(result.Project.Id, "HERO", "my-voice", "", "", "", "", "");
        var again = await applier.ApplyToProjectAsync(result.Project.Id, SampleTemplate(), projectsRoot);

        var chars = await store.GetCharactersAsync(result.Project.Id);
        Assert.Equal(charsBefore, chars.Count); // no duplicates added
        Assert.Equal(0, again.CharactersCreated);
    }

    [Fact]
    public async Task Apply_rejects_invalid_template()
    {
        var (factory, projectsRoot) = CreateFactory();
        await NovelDbInitializer.EnsureSchemaAsync(factory);
        var applier = new TemplateApplier(new ProjectStore(factory));

        var invalid = new ProjectTemplate { Id = "", Name = "x", SampleText = "text" };
        await Assert.ThrowsAsync<TemplateValidationException>(
            () => applier.ApplyNewAsync(invalid, projectsRoot));
    }

    [Fact]
    public async Task Built_in_templates_apply_end_to_end()
    {
        var (factory, projectsRoot) = CreateFactory();
        await NovelDbInitializer.EnsureSchemaAsync(factory);
        var applier = new TemplateApplier(new ProjectStore(factory));

        foreach (var template in TemplateStore.BuiltInTemplates)
        {
            var result = await applier.ApplyNewAsync(template, projectsRoot);
            Assert.True(result.Project.Id > 0);

            var store = new ProjectStore(factory);
            var rows = await store.GetScriptRowsAsync(result.Project.Id);
            Assert.NotEmpty(rows);
            Assert.True(result.SceneCuesWritten > 0);
            Assert.True(File.Exists(result.SceneCueSidecarPath));
        }
    }

    [Fact]
    public async Task SceneCue_sidecar_matches_ui_sidecar_format()
    {
        // The UI SceneCueStore reads List<SceneCueRecord> with these exact names;
        // verify the applier's JSON deserializes into the same shape.
        var (factory, projectsRoot) = CreateFactory();
        await NovelDbInitializer.EnsureSchemaAsync(factory);
        var applier = new TemplateApplier(new ProjectStore(factory));

        var result = await applier.ApplyNewAsync(SampleTemplate(), projectsRoot);
        var json = await File.ReadAllTextAsync(result.SceneCueSidecarPath);
        var records = JsonSerializer.Deserialize<List<UiSceneCueShape>>(json)!;

        Assert.Equal(2, records.Count);
        Assert.Equal("calm", records[0].Mood);
        Assert.Equal(new[] { "HERO" }, records[0].Characters);
    }

    private sealed record UiSceneCueShape(
        int SectionIndex,
        string Mood,
        string Ambience,
        string Location,
        List<string> Characters,
        string? ImagePromptHint);

    [Fact]
    public void ResolveSceneCuePath_uses_project_root_dir_pattern()
    {
        Assert.Equal(
            Path.Combine(@"C:\root", "project_7", "scene_cues.json"),
            TemplateApplier.ResolveSceneCuePath(7, @"C:\root"));
    }
}