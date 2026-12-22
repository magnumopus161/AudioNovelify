using AudioNovelify.AnnotationStudio;
using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Series;
using Xunit;
using Xunit.Abstractions;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// Series backbone end-to-end: create series -> volume 1 rows + memory save
/// -> bind volume 2 -> seed -> assert the inherited cast and scene summary.
/// Real SQLite + real stores; no external services.
/// </summary>
public sealed class SeriesE2E(ITestOutputHelper output)
{
    [Fact]
    public async Task Series_SeedsVolume2_WithCastAndSummary()
    {
        var db = await TempDb.CreateAsync(nameof(SeriesE2E));
        var projects = new ProjectStore(db.Factory);
        var series = new SeriesStore(db.Factory);
        var memory = new SeriesMemoryStore(db.Factory);

        // ---- Series + volume 1 ----
        var s = await series.CreateSeriesAsync("Ashes of the Harbor");
        Assert.True(s.Id > 0);

        var vol1 = await projects.CreateProjectAsync("Volume 1: The Storm", "first volume");
        await series.BindProjectToSeriesAsync(vol1.Id, s.Id);

        var bound = await series.GetSeriesForProjectAsync(vol1.Id);
        Assert.NotNull(bound);
        Assert.Equal(s.Id, bound!.Id);

        // Series-level cast registry.
        await series.UpsertSeriesCharacterAsync(s.Id, "Minh",
            visualDescription: "weathered first officer",
            voiceJson: """{"voice":"voice-minh-01"}""");
        await series.UpsertSeriesCharacterAsync(s.Id, "Lan",
            visualDescription: "harbor lighthouse keeper");

        // Volume 1 rows.
        var chunks = new[]
        {
            new ScriptChunk(1, "NARRATOR", "The storm arrived before dawn, and the harbor never slept through it.", "tense", 0.7, "low, urgent", "pending"),
            new ScriptChunk(2, "Minh", "Hold the line. Everyone aboard matters tonight.", "tense", 0.8, "steady command", "pending"),
        };
        var rows = await projects.InsertChapterScriptAsync(vol1.Id, 0, chunks);
        Assert.Equal(2, rows.Count);

        // Volume 1 story state absorbed into an accumulator, then saved as memory.
        var accumulator = new SceneSummaryAccumulator();
        accumulator.Absorb(new SceneAnnotation(
            SectionIndex: 0,
            Chunks: [],
            Scene: new SceneMeta("tense", "storm wind", "harbor", ["Minh", "Lan"], null),
            Summary: "A storm hits the harbor at dawn; Minh takes command of the evacuation."));
        accumulator.Absorb(new SceneAnnotation(
            SectionIndex: 1,
            Chunks: [],
            Scene: new SceneMeta("tense", "rain", "bridge", ["Minh"], null),
            Summary: "Minh rallies the crew as the water rises."));

        await memory.SaveMemoryAsync(s.Id, vol1.Id, accumulator);

        var snapshot = await memory.LoadMemoryAsync(s.Id);
        Assert.NotNull(snapshot);
        Assert.Equal(2, snapshot!.Scenes.Count);
        Assert.Contains("Minh", snapshot.KnownCharacters);
        Assert.Contains("Lan", snapshot.KnownCharacters);
        Assert.Equal(vol1.Id, snapshot.SourceProjectId);
        output.WriteLine($"Vol 1 memory saved: {snapshot.Scenes.Count} scenes, {snapshot.KnownCharacters.Count} characters.");

        // ---- Volume 2: bind + seed ----
        var vol2 = await projects.CreateProjectAsync("Volume 2: The Aftermath", "second volume");
        await series.BindProjectToSeriesAsync(vol2.Id, s.Id);

        var seeded = await memory.SeedAnnotationAsync(vol2.Id);
        Assert.NotNull(seeded);
        Assert.Equal(2, seeded!.SceneCount);
        Assert.Equal("Minh rallies the crew as the water rises.", seeded.PreviousSceneSummary);
        Assert.Contains("Minh", seeded.KnownCharacters);
        Assert.Contains("Lan", seeded.KnownCharacters);

        // Seeded cast exists as volume 2 character rows.
        var vol2Chars = await projects.GetCharactersAsync(vol2.Id);
        Assert.Contains(vol2Chars, c => c.Name == "Minh");
        Assert.Contains(vol2Chars, c => c.Name == "Lan");

        // The registry copy path adds the same cast without duplicating existing names.
        var copied = await series.CopySeriesCharactersToProjectAsync(vol2.Id, s.Id);
        Assert.Empty(copied); // both names already seeded above
        var vol2CharsAfter = await projects.GetCharactersAsync(vol2.Id);
        Assert.Equal(2, vol2CharsAfter.Count);

        // Volume 2 rows persist independently of volume 1.
        var vol2Rows = await projects.InsertChapterScriptAsync(vol2.Id, 0, new[]
        {
            new ScriptChunk(1, "Lan", "The tide is out, but the harbor remembers.", "sad", 0.6, "quiet", "pending"),
        });
        Assert.Single(vol2Rows);
        var vol1Rows = await projects.GetScriptRowsAsync(vol1.Id);
        Assert.Equal(2, vol1Rows.Count);

        output.WriteLine("Series E2E complete: cast + summary inherited by volume 2.");
    }
}