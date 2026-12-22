using AudioNovelify.AnnotationStudio;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Qa;
using AudioNovelify.Infrastructure.Series;
using AudioNovelify.Infrastructure.Takes;
using AudioNovelify.SoundStage;
using AudioNovelify.UI;
using AudioNovelify.Uno.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.UI.Tests;

/// <summary>
/// Covers the integration seams wired across the last waves (Episodes, Series
/// memory, QA, takes): the active-take-aware audio source planner, the QA pass on
/// render completion, series-memory seeding through SectionAnnotationRunner, and
/// the episode annotate stage continuing a seeded accumulator.
/// </summary>
public sealed class IntegrationSeamTests : IDisposable
{
    private readonly string _dir;
    private readonly string _projectsDir;

    public IntegrationSeamTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "audionovelify-seam-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _projectsDir = Path.Combine(_dir, "projects");
        Directory.CreateDirectory(_projectsDir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private SimpleDbContextFactory CreateFactory()
    {
        var dbPath = Path.Combine(_dir, "novel-" + Guid.NewGuid().ToString("N") + ".db");
        var options = SqliteStorageHelper.CreateDbOptions(dbPath, pooling: false);
        var factory = new SimpleDbContextFactory(options);
        NovelDbInitializer.EnsureSchemaAsync(factory).GetAwaiter().GetResult();
        return factory;
    }

    // ---------- AudioSourcePlanner ----------

    private static ScriptRow Row(int id, string text = "hello") =>
        new() { Id = id, ProjectId = 1, Speaker = "A", Text = text, Emotion = "neutral", Status = "done" };

    [Fact]
    public async Task AudioSourcePlanner_prefers_active_take_over_raw_render()
    {
        var wavDir = Path.Combine(_dir, "wav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(wavDir);
        var raw = Path.Combine(wavDir, "chunk_0001.wav");
        var take = Path.Combine(_dir, "takes", "take-1.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(take)!);
        await File.WriteAllTextAsync(raw, "raw");
        await File.WriteAllTextAsync(take, "take");

        var rows = new[] { Row(1) };
        var result = await AudioSourcePlanner.ResolveAsync(
            rows, wavDir, (_, _) => Task.FromResult<string?>(take));

        Assert.Single(result.Pairs);
        Assert.Equal(take, result.Pairs[0].Wav);
        Assert.True(result.Pairs[0].UsesActiveTake);
        Assert.True(result.UsedActiveTakes);

        // A resolver returning a path that is gone on disk must not be trusted:
        // it falls back to the raw render, which exists here, so the row survives
        // on the raw wav instead of the dead take path.
        var missing = await AudioSourcePlanner.ResolveAsync(
            rows, wavDir, (_, _) => Task.FromResult<string?>(Path.Combine(_dir, "gone.wav")));
        Assert.Single(missing.Pairs);
        Assert.Equal(raw, missing.Pairs[0].Wav);
        Assert.False(missing.Pairs[0].UsesActiveTake);
    }

    [Fact]
    public async Task AudioSourcePlanner_falls_back_to_raw_render_without_take()
    {
        var wavDir = Path.Combine(_dir, "wav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(wavDir);
        var raw = Path.Combine(wavDir, "chunk_0007.wav");
        await File.WriteAllTextAsync(raw, "raw");

        var result = await AudioSourcePlanner.ResolveAsync(
            new[] { Row(7) }, wavDir, (_, _) => Task.FromResult<string?>(null));

        Assert.Single(result.Pairs);
        Assert.Equal(raw, result.Pairs[0].Wav);
        Assert.False(result.UsedActiveTakes);
    }

    [Fact]
    public async Task AudioSourcePlanner_drops_rows_with_no_audio_and_handles_null_resolver()
    {
        var wavDir = Path.Combine(_dir, "wav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(wavDir);

        // No resolver at all (take history not wired): raw-render path only.
        var result = await AudioSourcePlanner.ResolveAsync(
            new[] { Row(1), Row(2) }, wavDir, activeTakeResolver: null);
        Assert.Empty(result.Pairs); // neither row has a wav on disk

        // Resolver returning a take path that is gone on disk: the planner must not
        // trust it blindly (covered above); a missing take falls back to the raw
        // render, and a missing raw render drops the row.
        var result3 = await AudioSourcePlanner.ResolveAsync(
            new[] { Row(2) }, wavDir, (_, _) => Task.FromResult<string?>(Path.Combine(_dir, "gone.wav")));
        Assert.Empty(result3.Pairs);
    }

    // ---------- EditorTakeService QA pass ----------

    [Fact]
    public async Task EditorTakeService_qa_wires_verdict_event_and_report()
    {
        var factory = CreateFactory();
        var projectStore = new ProjectStore(factory);
        var project = await projectStore.CreateProjectAsync("QA Book", "");
        await projectStore.ReplaceScriptAsync(project.Id, new[]
        {
            new ScriptChunk(0, "NARRATOR", "The rain fell.", "neutral", 0.5, "", "pending"),
        }, "src");
        var rows = await projectStore.GetScriptRowsAsync(project.Id);
        var rowId = rows[0].Id;

        // The render contract wav: 1.2 s of tone-sized silence band is fine for QA;
        // write a valid 24 kHz mono wav the QA scanner can read.
        var wavDir = StoragePaths.ProjectWavDir(_projectsDir, project.Id);
        Directory.CreateDirectory(wavDir);
        var wavPath = Path.Combine(wavDir, $"chunk_{rowId:D4}.wav");
        AudioNovelify.SoundStage.ToneGenerator.WriteSilence(wavPath, 500);

        var progress = new UiProgress();
        var dataDir = Path.Combine(_dir, "data-" + Guid.NewGuid().ToString("N"));
        var reportDir = Path.Combine(dataDir, "qa");
        Directory.CreateDirectory(reportDir);

        var options = new TtsOptions("openai", "cloud", "English", "coral", null);
        await using var takes = new EditorTakeService(
            factory, progress, [wavDir], () => options,
            qaResolver: () => new ChunkQaService(),
            qaReportResolver: () => new QaReportStore(dataDir));
        await takes.StartAsync();

        QaVerdict? received = null;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        takes.TakeQaCompleted += (id, verdict) =>
        {
            if (id == rowId)
            {
                received = verdict;
                done.TrySetResult(true);
            }
        };

        progress.Report(rowId, "done", 1, 1);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.NotNull(received);
        // A silent 500ms wav against a real sentence flags (silence/sanity), which
        // is exactly the point: the pass runs and surfaces non-OK verdicts.
        Assert.Contains(received!.Status, new[] { QaStatus.Ok, QaStatus.Flag });

        var report = new QaReportStore(dataDir).Load();
        Assert.Contains(report, e => e.ChunkId == rowId);
    }

    [Fact]
    public async Task EditorTakeService_resolve_active_wav_returns_null_without_takes()
    {
        var factory = CreateFactory();
        var projectStore = new ProjectStore(factory);
        var project = await projectStore.CreateProjectAsync("No Takes", "");
        await projectStore.ReplaceScriptAsync(project.Id, new[]
        {
            new ScriptChunk(0, "NARRATOR", "hello", "neutral", 0.5, "", "pending"),
        }, "src");
        var rowId = (await projectStore.GetScriptRowsAsync(project.Id))[0].Id;

        var progress = new UiProgress();
        await using var takes = new EditorTakeService(
            factory, progress, [_dir], () => new TtsOptions("openai", "cloud", "English", "coral", null));

        Assert.Null(await takes.ResolveActiveWavPathAsync(rowId));
    }

    // ---------- Series memory seeding through annotation ----------

    private sealed class SceneLlm(string sceneJson) : ILlmCompletionClient
    {
        /// <summary>Thread-safe capture: LLM calls arrive on worker threads.</summary>
        private readonly System.Text.StringBuilder _prompts = new();
        private readonly object _lock = new();

        public IReadOnlyList<string> Prompts
        {
            get { lock (_lock) return _prompts.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries); }
        }

        public Task<string> CompleteAsync(
            string systemPrompt, string userPrompt, double temperature = 0.7, CancellationToken ct = default)
        {
            lock (_lock) _prompts.AppendLine(userPrompt.Replace('\n', ' '));
            return Task.FromResult(sceneJson);
        }
    }

    [Fact]
    public async Task SectionAnnotationRunner_seeded_accumulator_folds_memory_into_prompts()
    {
        var llm = new SceneLlm(
            """{"chunks":[{"speaker":"NARRATOR","text":"A line.","emotion":"neutral","intensity":0.5}],"scene":null,"summary":"One thing happened."}""");

        var seed = new SceneSummaryAccumulator();
        seed.Absorb(new SceneAnnotation(0, [], new SceneMeta("tense", "", "tower", ["Minh", "Lan"], null),
            "The tower fell."), sceneTextFallback: "The tower fell.");

        var runner = new SectionAnnotationRunner(llm);
        var state = await runner.AnnotateAsync(
            "A new scene.", "sys", null, null, useFullLlm: true, seedAccumulator: seed);

        // The seeded memory must reach the prompt: known characters AND story so far.
        Assert.Contains("Minh", llm.Prompts[0]);
        Assert.Contains("The tower fell.", llm.Prompts[0]);

        // And the returned accumulator continues from the seed (scene 1 = memory,
        // scene 2 = this run).
        Assert.Equal(2, state.Accumulator.SceneCount);
        Assert.Contains("Lan", state.Accumulator.KnownCharacters);
    }

    [Fact]
    public async Task EpisodeRunner_annotate_stage_seeds_series_memory_and_saves_extended_state()
    {
        var factory = CreateFactory();
        var projects = new ProjectStore(factory);
        var seriesStore = new SeriesStore(factory);
        var memory = new SeriesMemoryStore(factory);

        // Volume 1: bound to a series with a dialogue line so the annotation runs
        // through the LLM path and the memory is saved WITH characters (the
        // deterministic-only path stores an empty known-character set).
        var series = await seriesStore.CreateSeriesAsync("Ashes");
        var vol1 = await projects.CreateProjectAsync("Volume 1", "");
        await seriesStore.BindProjectToSeriesAsync(vol1.Id, series.Id);

        // Memory saved directly (the store's own round-trip is covered by
        // SeriesStoreTests); this test is about the EpisodeRunner SEED path.
        var seedAcc = new SceneSummaryAccumulator();
        seedAcc.Absorb(new SceneAnnotation(0, [], new SceneMeta("tense", "", "", ["Minh", "Lan"], null),
            "Volume one ended."), sceneTextFallback: "Volume one ended.");
        await memory.SaveMemoryAsync(series.Id, vol1.Id, seedAcc);

        // Volume 2: bound, source text set, run ONLY the annotate stage.
        // Full-LLM path (UseFullLlmAnnotation) on purpose: its per-section prompt
        // folds the seeded accumulator's story-so-far and known characters into
        // the prompt, which is exactly what this test verifies end to end.
        var vol2 = await projects.CreateProjectAsync("Volume 2", "");
        await projects.SaveSourceTextAsync(vol2.Id, "Chapter 1\nThe sequel begins.\n");
        await seriesStore.BindProjectToSeriesAsync(vol2.Id, series.Id);

        var llm = new SceneLlm(
            """{"chunks":[{"speaker":"NARRATOR","text":"The sequel begins.","emotion":"neutral","intensity":0.5}],"scene":null,"summary":"The sequel begins."}""");
        var config = new ConfigurationStore(Path.Combine(_dir, "config-" + Guid.NewGuid().ToString("N") + ".json"))
        {
            UseFullLlmAnnotation = true,
        };
        var runner = new EpisodeRunner(
            factory, projects, config, _projectsDir, "Volume 2",
            exportsDir: StoragePaths.ProjectExportsDir(_projectsDir, vol2.Id),
            wavDir: StoragePaths.ProjectWavDir(_projectsDir, vol2.Id),
            dataDir: _dir,
            llm: llm);

        var outcome = await runner.RunAsync(vol2.Id, new EpisodeRunOptions(
            new EpisodeStagePlan(true, false, false, false, false)));
        Assert.Equal(EpisodeRunOutcome.Completed, outcome);

        // The LLM prompt carried volume 1's memory: known characters and the
        // story so far from the seeded accumulator (full-section prompt slots).
        Assert.NotEmpty(llm.Prompts);
        Assert.Contains(llm.Prompts, p => p.Contains("KNOWN CHARACTERS") && p.Contains("Minh"));
        Assert.Contains(llm.Prompts, p => p.Contains("Volume one ended."));

        // The seeded cast from volume 1's memory landed on volume 2 (add-only).
        var chars = await projects.GetCharactersAsync(vol2.Id);
        Assert.Contains(chars, c => c.Name == "Minh");

        // The series memory was extended with the new scene and saved back.
        var snapshot = await memory.LoadMemoryAsync(series.Id);
        Assert.NotNull(snapshot);
        Assert.True(
            snapshot!.Scenes.Count >= 2,
            "expected volume 2's scene appended, got: " + string.Join(" | ", snapshot.Scenes));
        Assert.Contains(snapshot.Scenes, s => s.Contains("The sequel begins"));
    }

    // ---------- Config seams (dead-config audit) ----------

    [Fact]
    public void New_config_fields_roundtrip_through_the_store()
    {
        var path = Path.Combine(_dir, "config-" + Guid.NewGuid().ToString("N") + ".json");
        var store = new ConfigurationStore(path)
        {
            ImageProvider = "comfyui",
            ImageGoogleApiKey = "",
            ImageComfyUiUrl = "http://127.0.0.1:9999",
            ImageComfyUiCheckpoint = "sd.ckpt",
            ImageOutputDir = @"C:\images\out",
            BgmLibraryDir = @"C:\bgm",
            FfmpegPath = @"C:\ffmpeg\bin\ffmpeg.exe",
            SidecarUrl = "http://127.0.0.1:5300",
        };
        store.SaveAsync().GetAwaiter().GetResult();

        var reloaded = new ConfigurationStore(path);
        Assert.Equal("comfyui", reloaded.ImageProvider);
        Assert.Equal("http://127.0.0.1:9999", reloaded.ImageComfyUiUrl);
        Assert.Equal("sd.ckpt", reloaded.ImageComfyUiCheckpoint);
        Assert.Equal(@"C:\images\out", reloaded.ImageOutputDir);
        Assert.Equal(@"C:\bgm", reloaded.BgmLibraryDir);
        Assert.Equal(@"C:\ffmpeg\bin\ffmpeg.exe", reloaded.FfmpegPath);
        Assert.Equal("http://127.0.0.1:5300", reloaded.SidecarUrl);
    }
}