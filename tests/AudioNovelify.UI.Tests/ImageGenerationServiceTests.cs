using AudioNovelify.CostStudio;
using AudioNovelify.Gateway;
using AudioNovelify.ImageStudio;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using AudioNovelify.Uno.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.UI.Tests;

/// <summary>
/// Covers the Uno ImageGenerationService: provider resolution from configuration
/// (none/gemini/comfyui), output-dir resolution, the GenerateImagesAsync entry
/// point (disabled path, real stage run against a fake provider), and the
/// scene-cue-aware prompt building it delegates to the Gateway stage.
/// </summary>
public sealed class ImageGenerationServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly string _configPath;
    private readonly string _projectsDir;
    private readonly string _dataDir;

    public ImageGenerationServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "audionovelify-igen-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _configPath = Path.Combine(_dir, "config.json");
        _projectsDir = Path.Combine(_dir, "projects");
        _dataDir = Path.Combine(_dir, "data");
        Directory.CreateDirectory(_projectsDir);
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private (SimpleDbContextFactory Factory, int ProjectId) CreateDbWithProject()
    {
        var dbPath = Path.Combine(_dir, "novel-" + Guid.NewGuid().ToString("N") + ".db");
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        var factory = new SimpleDbContextFactory(options);
        NovelDbInitializer.EnsureSchemaAsync(factory).GetAwaiter().GetResult();

        using var db = factory.CreateDbContext();
        var project = new ProjectRow { Name = "Image Book", Description = "", SourceText = "" };
        db.Projects.Add(project);
        db.SaveChanges();

        db.ScriptRows.Add(new ScriptRow
        {
            ProjectId = project.Id,
            Speaker = "Minh",
            Text = "Rain fell on the rooftop.",
            Emotion = "tense",
            Intensity = 0.8,
            ChapterIndex = 0,
        });
        db.Characters.Add(new CharacterRow
        {
            ProjectId = project.Id,
            Name = "Minh",
            Voice = "coral",
            PersonaDescription = "short black hair, amber eyes",
        });
        db.SaveChanges();
        return (factory, project.Id);
    }

    private ImageGenerationService CreateService(ConfigurationStore config) =>
        new(new SimpleDbContextFactory(new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite("Data Source=:memory:").Options),
            config, _projectsDir, _dataDir);

    private ConfigurationStore Config() => new(_configPath);

    // ---------- Provider resolution ----------

    [Fact]
    public void ResolveProvider_None_ReturnsNull()
    {
        var config = Config();
        config.ImageProvider = "none";
        var service = CreateService(config);
        Assert.Null(service.ResolveProvider());
    }

    [Fact]
    public void ResolveProvider_GeminiWithoutKey_ReturnsNull()
    {
        var config = Config();
        config.ImageProvider = "gemini";
        config.ImageGoogleApiKey = "";
        var service = CreateService(config);
        Assert.Null(service.ResolveProvider());
    }

    [Fact]
    public void ResolveProvider_GeminiWithKey_ReturnsGoogleProvider()
    {
        var config = Config();
        config.ImageProvider = "gemini";
        config.ImageGoogleApiKey = "test-key";
        var service = CreateService(config);
        var provider = service.ResolveProvider();
        Assert.IsType<GoogleImageProvider>(provider);
    }

    [Fact]
    public void ResolveProvider_ComfyUi_ReturnsComfyProvider()
    {
        var config = Config();
        config.ImageProvider = "comfyui";
        config.ImageComfyUiUrl = "http://127.0.0.1:8188";
        var service = CreateService(config);
        var provider = service.ResolveProvider();
        Assert.IsType<ComfyUiImageProvider>(provider);
    }

    // ---------- Output dir ----------

    [Fact]
    public void ResolveOutputDir_Default_IsProjectsImages()
    {
        var config = Config();
        var service = new ImageGenerationService(
            new SimpleDbContextFactory(new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite("Data Source=:memory:").Options),
            config, _projectsDir, _dataDir);

        Assert.Equal(Path.Combine(_projectsDir, "images"), service.ResolveOutputDir());
    }

    [Fact]
    public void ResolveOutputDir_Configured_IsUsedAndCreated()
    {
        var config = Config();
        var outDir = Path.Combine(_dir, "my-images");
        config.ImageOutputDir = outDir;
        var service = new ImageGenerationService(
            new SimpleDbContextFactory(new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite("Data Source=:memory:").Options),
            config, _projectsDir, _dataDir);

        Assert.Equal(outDir, service.ResolveOutputDir());
        Assert.True(Directory.Exists(outDir));
    }

    // ---------- GenerateImagesAsync ----------

    [Fact]
    public async Task GenerateImages_DisabledProvider_ReturnsFalseWithoutWork()
    {
        var (factory, projectId) = CreateDbWithProject();
        var service = new ImageGenerationService(factory, Config(), _projectsDir, _dataDir);

        var ok = await service.GenerateImagesAsync(projectId);

        Assert.False(ok);
    }

    [Fact]
    public async Task GenerateImages_GeminiWithoutKey_ReturnsFalse()
    {
        var (factory, projectId) = CreateDbWithProject();
        var config = Config();
        config.ImageProvider = "gemini";
        var service = new ImageGenerationService(factory, config, _projectsDir, _dataDir);

        var ok = await service.GenerateImagesAsync(projectId);

        Assert.False(ok);
    }

    [Fact]
    public async Task GenerateImages_WithFakeProvider_WritesImagesAndLedgerEntries()
    {
        var (factory, projectId) = CreateDbWithProject();
        var config = Config();
        config.ImageProvider = "gemini"; // only used for the disabled check; we inject a fake
        var service = new ImageGenerationService(factory, config, _projectsDir, _dataDir);

        var provider = new FakeImageProvider();
        var stage = service.BuildStage(projectId, provider);
        var context = new PipelineStageContext(0, projectId, PipelineStage.Images, 1);
        var outcome = await stage.ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(PipelineStageOutcome.Success, outcome);
        Assert.Single(provider.Requests);

        // Stable per-chunk copy landed under the project root.
        var stable = Path.Combine(StoragePaths.ProjectRootDir(_projectsDir, projectId), "images", "0001.png");
        Assert.True(File.Exists(stable));

        // Ledger recorded the image spend under the 'image' category.
        var ledger = new CostLedger(Path.Combine(_dataDir, "cost-ledger.jsonl"));
        var read = await ledger.ReadAllAsync();
        var entry = Assert.Single(read.Entries);
        Assert.Equal(CostCategories.Image, entry.Category);
        Assert.Equal(projectId.ToString(), entry.ProjectId);
    }

    [Fact]
    public async Task BuildStage_UsesCharacterPersonaDescriptionAsVisualFallback()
    {
        var (factory, projectId) = CreateDbWithProject();
        var provider = new CapturingProvider();
        var service = new ImageGenerationService(factory, Config(), _projectsDir, _dataDir);
        var stage = service.BuildStage(projectId, provider);

        await stage.ExecuteAsync(
            new PipelineStageContext(0, projectId, PipelineStage.Images, 1),
            CancellationToken.None);

        var request = Assert.Single(provider.Requests);
        Assert.Contains("short black hair, amber eyes", request.Prompt);
    }

    [Fact]
    public async Task BuildStage_AppliesSceneCueSidecar()
    {
        var (factory, projectId) = CreateDbWithProject();
        var root = StoragePaths.ProjectRootDir(_projectsDir, projectId);
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "scene_cues.json"), """
        [
          { "SectionIndex": 0, "Mood": "tense", "Ambience": "rain", "Location": "rooftop",
            "Characters": ["Minh"], "ImagePromptHint": "wide establishing shot" }
        ]
        """);

        var provider = new CapturingProvider();
        var service = new ImageGenerationService(factory, Config(), _projectsDir, _dataDir);
        var stage = service.BuildStage(projectId, provider);

        await stage.ExecuteAsync(
            new PipelineStageContext(0, projectId, PipelineStage.Images, 1),
            CancellationToken.None);

        var request = Assert.Single(provider.Requests);
        Assert.Contains("Setting: rooftop.", request.Prompt);
        Assert.Contains("wide establishing shot", request.Prompt);
    }

    private sealed class FakeImageProvider : IImageProvider
    {
        public List<ImageRequest> Requests { get; } = new();
        public string Name => "fake";

        public Task<ImageResult> GenerateAsync(ImageRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ImageResult(new byte[] { 1, 2, 3 }, "image/png", Name));
        }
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
}