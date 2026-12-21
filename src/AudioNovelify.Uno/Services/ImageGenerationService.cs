using AudioNovelify.CostStudio;
using AudioNovelify.Gateway;
using AudioNovelify.ImageStudio;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Uno.Services;

/// <summary>
/// Uno-app wrapper around the Gateway <see cref="ImageStudioImageStage"/> so the
/// pipeline (and, later, a 'Generate images' UI button) can call image generation
/// with everything resolved from <see cref="ConfigurationStore"/>: provider choice
/// (none/gemini/comfyui), Google API key (DPAPI-protected), ComfyUI URL, and the
/// output folder.
/// </summary>
/// <remarks>
/// Follow-up (do NOT wire here yet): the 'Generate images' button belongs in the
/// results/gallery surface (ResultComponent or a dedicated IllustrationsComponent);
/// this service only exposes the entry point.
/// </remarks>
public sealed class ImageGenerationService
{
    private readonly IDbContextFactory<NovelDbContext> _dbFactory;
    private readonly ConfigurationStore _config;
    private readonly string _projectsDir;
    private readonly string _dataDir;

    public ImageGenerationService(
        IDbContextFactory<NovelDbContext> dbFactory,
        ConfigurationStore config,
        string projectsDir,
        string dataDir)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _projectsDir = projectsDir ?? throw new ArgumentNullException(nameof(projectsDir));
        _dataDir = dataDir ?? throw new ArgumentNullException(nameof(dataDir));
    }

    /// <summary>Resolved image provider for the current configuration, or null when disabled.</summary>
    public IImageProvider? ResolveProvider()
    {
        var provider = (_config.ImageProvider ?? "none").Trim().ToLowerInvariant();
        return provider switch
        {
            "gemini" => string.IsNullOrWhiteSpace(_config.ImageGoogleApiKey)
                ? null
                : new GoogleImageProvider(_config.ImageGoogleApiKey),
            "comfyui" => new ComfyUiImageProvider(
                _config.ImageComfyUiUrl,
                _config.ImageComfyUiCheckpoint),
            _ => null,
        };
    }

    /// <summary>
    /// Generates scene illustrations for one project: builds the pipeline stage from
    /// current configuration and runs it. Returns false when image generation is
    /// disabled (provider "none") or misconfigured (gemini without a key); a null
    /// project context means the project root does not exist yet.
    /// </summary>
    public async Task<bool> GenerateImagesAsync(
        int projectId,
        CancellationToken ct = default)
    {
        var provider = ResolveProvider();
        if (provider is null)
            return false;

        var stage = BuildStage(projectId, provider);
        var context = new PipelineStageContext(0, projectId, PipelineStage.Images, 1);
        var outcome = await stage.ExecuteAsync(context, ct);
        return outcome == PipelineStageOutcome.Success;
    }

    /// <summary>Builds the configured image stage for a project (test/host seam).</summary>
    public ImageStudioImageStage BuildStage(int projectId, IImageProvider provider)
    {
        var outputDir = ResolveOutputDir();
        var ledger = new CostLedger(Path.Combine(_dataDir, "cost-ledger.jsonl"));

        return new ImageStudioImageStage(
            _dbFactory,
            provider,
            id => new ImageProjectContext(
                id,
                ImagesDir: outputDir,
                ProjectRootDir: StoragePaths.ProjectRootDir(_projectsDir, id)),
            () => LoadCharacterVisuals(projectId),
            ledger);
    }

    /// <summary>
    /// Per-project image directory. When the user configured an explicit output folder,
    /// images live there directly (one shared hash cache across projects is fine: the
    /// cache key already includes the prompt, so identical scenes across projects
    /// share one file). Otherwise a shared <c>images</c> folder under the projects root.
    /// </summary>
    public string ResolveOutputDir()
    {
        if (!string.IsNullOrWhiteSpace(_config.ImageOutputDir))
        {
            var dir = _config.ImageOutputDir.Trim();
            Directory.CreateDirectory(dir);
            return dir;
        }

        return Path.Combine(_projectsDir, "images");
    }

    /// <summary>
    /// Loads character visual descriptions for prompt building. The canonical
    /// VisualDescription column is an M3 schema item (not on CharacterRow yet);
    /// v1 falls back to PersonaDescription when present, and the character-name
    /// list comes from the project's character rows. Synchronous on purpose: the
    /// stage's visuals resolver is sync and the stage runs off the UI thread.
    /// </summary>
    private IReadOnlyList<CharacterVisual> LoadCharacterVisuals(int projectId)
    {
        using var db = _dbFactory.CreateDbContext();
        var rows = db.Characters.AsNoTracking()
            .Where(c => c.ProjectId == projectId)
            .Select(c => new { c.Name, c.PersonaDescription })
            .ToList();

        return rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Name))
            .Select(r => new CharacterVisual(r.Name.Trim(), r.PersonaDescription ?? ""))
            .ToList();
    }
}