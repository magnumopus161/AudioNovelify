using AudioNovelify.CostStudio;
using AudioNovelify.Gateway;
using AudioNovelify.ImageStudio;
using AudioNovelify.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

/// <summary>
/// Covers the ImageStudio-backed pipeline image stage (M2): cache hit/miss behavior,
/// cost-ledger recording under the 'image' category, per-chunk failure isolation,
/// scene-cue-aware prompt building, and deterministic seed derivation.
/// </summary>
public sealed class ImageStageTests : IDisposable
{
    private readonly string _dir;

    public ImageStageTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "audionovelify-image-stage-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ---------- Test doubles ----------

    private sealed class FakeImageProvider : IImageProvider
    {
        private readonly byte[] _bytes;
        public int CallCount;
        public List<ImageRequest> Requests { get; } = new();
        public string Name => "fake";

        public FakeImageProvider(byte[]? bytes = null)
        {
            _bytes = bytes ?? new byte[] { 1, 2, 3, 4 };
        }

        public Task<ImageResult> GenerateAsync(ImageRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            CallCount++;
            return Task.FromResult(new ImageResult(_bytes, "image/png", Name));
        }
    }

    private sealed class SimpleProvider : IImageProvider
    {
        public string Name => "google-gemini";
        public Task<ImageResult> GenerateAsync(ImageRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ImageResult(new byte[] { 9 }, "image/png", Name));
    }

    /// <summary>
    /// The stage keys its ledger provider/model mapping on the concrete provider type,
    /// so the ledger test drives a real GoogleImageProvider wired to a canned
    /// HttpMessageHandler (no network): generation succeeds, the entry is recorded.
    /// </summary>
    private static GoogleImageProvider CannedGoogleProvider(byte[] pngBytes) =>
        new("test-key", httpMessageHandler: new CannedHandler(pngBytes));

    private sealed class CannedHandler(byte[] pngBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var b64 = Convert.ToBase64String(pngBytes);
            var json = """
                {"candidates":[{"content":{"parts":[{"inlineData":{"mimeType":"image/png","data":"
                """ + b64 + """
                "}}]}}]}
                """;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private (SimpleDbContextFactory Factory, int ProjectId) CreateProjectWithChunks(params (string Speaker, string Text, int? Chapter)[] chunks)
    {
        var dbPath = Path.Combine(_dir, "novel-" + Guid.NewGuid().ToString("N") + ".db");
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        var factory = new SimpleDbContextFactory(options);
        factory.CreateDbContext(); // touch
        NovelDbInitializer.EnsureSchemaAsync(factory).GetAwaiter().GetResult();

        int projectId;
        using (var db = factory.CreateDbContext())
        {
            var project = new ProjectRow { Name = "Image Book", Description = "", SourceText = "" };
            db.Projects.Add(project);
            db.SaveChanges();
            projectId = project.Id;

            var id = 0;
            foreach (var (speaker, text, chapter) in chunks)
            {
                db.ScriptRows.Add(new ScriptRow
                {
                    ProjectId = projectId,
                    Speaker = speaker,
                    Text = text,
                    Emotion = "neutral",
                    Intensity = 0.5,
                    Instruct = "",
                    Status = "done",
                    ChapterIndex = chapter,
                });
                id++;
            }
            db.SaveChanges();
        }

        return (factory, projectId);
    }

    private ImageProjectContext ProjectContext()
    {
        var imagesDir = Path.Combine(_dir, "project_1", "images");
        var rootDir = Path.Combine(_dir, "project_1");
        Directory.CreateDirectory(imagesDir);
        Directory.CreateDirectory(rootDir);
        return new ImageProjectContext(1, imagesDir, rootDir);
    }

    private static PipelineStageContext Ctx(int projectId) =>
        new(1, projectId, PipelineStage.Images, 1);

    // ---------- Cache behavior ----------

    [Fact]
    public async Task Execute_GeneratesAndCaches_EveryChunkOnce()
    {
        var (factory, projectId) = CreateProjectWithChunks(
            ("Minh", "Rain fell on the rooftop.", 0),
            ("Lan", "She arrived soaked.", 0));
        var provider = new FakeImageProvider();
        var ledgerPath = Path.Combine(_dir, "ledger.jsonl");
        var stage = new ImageStudioImageStage(
            factory, provider, _ => ProjectContext(),
            () => [], new CostLedger(ledgerPath));

        var outcome = await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);

        Assert.Equal(PipelineStageOutcome.Success, outcome);
        Assert.Equal(2, provider.CallCount);

        // Re-run: cache hits, zero additional provider calls.
        var outcome2 = await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);
        Assert.Equal(PipelineStageOutcome.Success, outcome2);
        Assert.Equal(2, provider.CallCount);
    }

    [Fact]
    public async Task Execute_CacheHit_DoesNotRecordCost_OrCallProvider()
    {
        var (factory, projectId) = CreateProjectWithChunks(("Minh", "Hello.", 0));
        var provider = new FakeImageProvider();
        var ledgerPath = Path.Combine(_dir, "ledger-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var ledger = new CostLedger(ledgerPath);
        var stage = new ImageStudioImageStage(factory, provider, _ => ProjectContext(), () => [], ledger);

        await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);
        await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);

        Assert.Equal(1, provider.CallCount);
        var read = await ledger.ReadAllAsync();
        Assert.Single(read.Entries);
    }

    [Fact]
    public async Task Execute_LedgerRecordsImageCategoryWithEstimate()
    {
        var (factory, projectId) = CreateProjectWithChunks(("Minh", "Hello.", 0));
        var ledgerPath = Path.Combine(_dir, "ledger-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var ledger = new CostLedger(ledgerPath);
        var google = CannedGoogleProvider(new byte[] { 9 });
        var stage = new ImageStudioImageStage(
            factory, google, _ => ProjectContext(), () => [], ledger);

        await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);

        var read = await ledger.ReadAllAsync();
        var entry = Assert.Single(read.Entries);
        Assert.Equal(CostCategories.Image, entry.Category);
        Assert.Equal("google", entry.Provider);
        Assert.Equal(GoogleImageProvider.DefaultModel, entry.Model);
        Assert.Equal("image", entry.Usage.Unit);
        Assert.Equal(1, entry.Usage.Units);
        // Built-in estimate table has google/gemini-3.1-flash-image at $0.04/image.
        Assert.Equal(0.04, entry.EstimatedCost, 3);
        Assert.Equal("1", entry.ProjectId);
        Assert.Contains("image-chunk-", entry.ContentKey);
    }

    [Fact]
    public async Task Execute_LedgerRecordsZeroCost_ForUnpricedProvider()
    {
        var (factory, projectId) = CreateProjectWithChunks(("Minh", "Hello.", 0));
        var ledgerPath = Path.Combine(_dir, "ledger-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var ledger = new CostLedger(ledgerPath);
        var stage = new ImageStudioImageStage(
            factory, new FakeImageProvider(), _ => ProjectContext(), () => [], ledger);

        await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);

        var read = await ledger.ReadAllAsync();
        var entry = Assert.Single(read.Entries);
        Assert.Equal(CostCategories.Image, entry.Category);
        Assert.Equal("fake", entry.Provider);
        Assert.Equal(0, entry.EstimatedCost);
    }

    // ---------- Failure isolation ----------

    [Fact]
    public async Task Execute_ProviderFailureOnOneChunk_DoesNotKillTheBatch()
    {
        var (factory, projectId) = CreateProjectWithChunks(
            ("Minh", "First.", 0),
            ("Lan", "Second.", 0),
            ("Minh", "Third.", 0));

        // Fail only the middle chunk's generation.
        var provider = new ThrowingEveryOtherProvider();
        var ledgerPath = Path.Combine(_dir, "ledger-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var stage = new ImageStudioImageStage(
            factory, provider, _ => ProjectContext(), () => [], new CostLedger(ledgerPath));

        var outcome = await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);

        Assert.Equal(PipelineStageOutcome.Success, outcome);
        Assert.Equal(2, provider.CallCount); // two succeeded; the third threw
        // Only the two successful chunks were recorded.
        var read = await ledgerPath2Read(ledgerPath);
        Assert.Equal(2, read.Entries.Count);
    }

    private async Task<CostLedger.LedgerReadResult> ledgerPath2Read(string path) =>
        await new CostLedger(path).ReadAllAsync();

    private sealed class ThrowingEveryOtherProvider : IImageProvider
    {
        private int _attempts;
        public int CallCount;
        public string Name => "flaky";

        public Task<ImageResult> GenerateAsync(ImageRequest request, CancellationToken cancellationToken = default)
        {
            var n = Interlocked.Increment(ref _attempts);
            if (n == 2)
                throw new ImageGenerationException(Name, "simulated failure");
            CallCount++;
            return Task.FromResult(new ImageResult(new byte[] { 7 }, "image/png", Name));
        }
    }

    // ---------- Stable per-chunk copies ----------

    [Fact]
    public async Task Execute_WritesStablePerChunkImageFiles()
    {
        var (factory, projectId) = CreateProjectWithChunks(("Minh", "Hello.", 0));
        var context = ProjectContext();
        var provider = new FakeImageProvider(new byte[] { 5, 5, 5 });
        var stage = new ImageStudioImageStage(
            factory, provider, _ => context, () => [], new CostLedger(Path.Combine(_dir, "l.jsonl")));

        await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);

        var stable = Path.Combine(context.ProjectRootDir, "images", "0001.png");
        Assert.True(File.Exists(stable), "Stable per-chunk image should exist at images/0001.png");
        Assert.Equal(new byte[] { 5, 5, 5 }, await File.ReadAllBytesAsync(stable));
    }

    // ---------- Prompt building with scene cues ----------

    [Fact]
    internal void BuildPrompt_IncludesCueLocationAmbienceMoodAndHint()
    {
        var provider = new FakeImageProvider();
        var stage = new ImageStudioImageStage(
            new SimpleDbContextFactory(new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite("Data Source=:memory:").Options),
            provider, _ => ProjectContext(), () => [], new CostLedger(Path.Combine(_dir, "l2.jsonl")));

        var chunk = new ScriptRow
        {
            Speaker = "Minh",
            Text = "The rain fell.",
            Emotion = "tense",
            Intensity = 0.8,
            ChapterIndex = 2,
        };
        var cue = new ImageSceneCue(2, "tense", "rain", "rooftop", ["Minh"], "wide shot over the city");
        var visual = new CharacterVisual("Minh", "short black hair, amber eyes, school uniform");

        var prompt = stage.BuildPrompt(chunk, cue, [visual]);

        Assert.Contains("Setting: rooftop.", prompt);
        Assert.Contains("Ambience: rain.", prompt);
        Assert.Contains("Mood: tense.", prompt);
        Assert.Contains("wide shot over the city", prompt);
        // Character block from PromptBuilder: verbatim visual description.
        Assert.Contains("short black hair, amber eyes, school uniform", prompt);
        // Emotion direction from PromptBuilder.
        Assert.Contains("tense emotion", prompt);
    }

    [Fact]
    internal void BuildPrompt_NullCue_StillBuildsFromSceneOnly()
    {
        var provider = new FakeImageProvider();
        var stage = new ImageStudioImageStage(
            new SimpleDbContextFactory(new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite("Data Source=:memory:").Options),
            provider, _ => ProjectContext(), () => [], new CostLedger(Path.Combine(_dir, "l3.jsonl")));

        var chunk = new ScriptRow { Speaker = "NARRATOR", Text = "Quiet.", Emotion = "calm", Intensity = 0.2 };

        var prompt = stage.BuildPrompt(chunk, null, []);

        Assert.Contains("Scene:", prompt);
        Assert.DoesNotContain("Setting:", prompt);
    }

    [Fact]
    internal void BuildPrompt_SkipsCueWithNoContent()
    {
        var provider = new FakeImageProvider();
        var stage = new ImageStudioImageStage(
            new SimpleDbContextFactory(new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite("Data Source=:memory:").Options),
            provider, _ => ProjectContext(), () => [], new CostLedger(Path.Combine(_dir, "l4.jsonl")));

        var chunk = new ScriptRow { Speaker = "N", Text = "x", Emotion = "", Intensity = 0 };
        var emptyCue = new ImageSceneCue(0, "", "", "", [], null);

        var withCue = stage.BuildPrompt(chunk, emptyCue, []);
        var withoutCue = stage.BuildPrompt(chunk, null, []);

        Assert.Equal(withoutCue, withCue);
    }

    [Fact]
    internal void DeriveSeed_IsDeterministicAndBounded()
    {
        var a = ImageStudioImageStage.DeriveSeed(42);
        var b = ImageStudioImageStage.DeriveSeed(42);
        Assert.Equal(a, b);
        Assert.InRange(a, 0, int.MaxValue - 1);
        Assert.NotEqual(a, ImageStudioImageStage.DeriveSeed(43));
    }

    // ---------- Sidecar loading ----------

    [Fact]
    public async Task Execute_ReadsSceneCueSidecarFromProjectRoot()
    {
        var (factory, projectId) = CreateProjectWithChunks(("Minh", "Hello.", 0));
        var context = ProjectContext();
        var sidecarPath = Path.Combine(context.ProjectRootDir, "scene_cues.json");
        await File.WriteAllTextAsync(sidecarPath, """
        [
          { "SectionIndex": 0, "Mood": "tense", "Ambience": "rain", "Location": "rooftop",
            "Characters": ["Minh"], "ImagePromptHint": "wide shot" }
        ]
        """);

        var provider = new CapturingProvider();
        var stage = new ImageStudioImageStage(
            factory, provider, _ => context, () => [], new CostLedger(Path.Combine(_dir, "l5.jsonl")));

        await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);

        var request = Assert.Single(provider.Requests);
        Assert.Contains("Setting: rooftop.", request.Prompt);
        Assert.Contains("wide shot", request.Prompt);
    }

    [Fact]
    public async Task Execute_CorruptSidecar_IsTolerated()
    {
        var (factory, projectId) = CreateProjectWithChunks(("Minh", "Hello.", 0));
        var context = ProjectContext();
        await File.WriteAllTextAsync(
            Path.Combine(context.ProjectRootDir, "scene_cues.json"), "{ not json");

        var provider = new FakeImageProvider();
        var stage = new ImageStudioImageStage(
            factory, provider, _ => context, () => [], new CostLedger(Path.Combine(_dir, "l6.jsonl")));

        var outcome = await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);

        Assert.Equal(PipelineStageOutcome.Success, outcome);
        Assert.Equal(1, provider.CallCount);
    }

    private sealed class CapturingProvider : IImageProvider
    {
        public List<ImageRequest> Requests { get; } = new();
        public string Name => "capture";

        public Task<ImageResult> GenerateAsync(ImageRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ImageResult(new byte[] { 1 }, "image/png", Name));
        }
    }

    // ---------- Options ----------

    [Fact]
    public async Task Execute_MaxChunks_BoundsGeneration()
    {
        var (factory, projectId) = CreateProjectWithChunks(
            ("A", "one", 0), ("B", "two", 0), ("C", "three", 0));
        var context = ProjectContext();
        var provider = new FakeImageProvider();
        var stage = new ImageStudioImageStage(
            factory, provider, _ => context, () => [], new CostLedger(Path.Combine(_dir, "l7.jsonl")),
            new ImageStageOptions(MaxChunks: 2));

        await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);

        Assert.Equal(2, provider.CallCount);
    }

    [Fact]
    public async Task Execute_NoChunks_IsNoOpSuccess()
    {
        var (factory, projectId) = CreateProjectWithChunks();
        var provider = new FakeImageProvider();
        var stage = new ImageStudioImageStage(
            factory, provider, _ => ProjectContext(), () => [], new CostLedger(Path.Combine(_dir, "l8.jsonl")));

        var outcome = await stage.ExecuteAsync(Ctx(projectId), CancellationToken.None);

        Assert.Equal(PipelineStageOutcome.Success, outcome);
        Assert.Equal(0, provider.CallCount);
    }
}