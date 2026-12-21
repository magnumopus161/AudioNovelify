using AudioNovelify.CostStudio;
using AudioNovelify.ImageStudio;
using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Gateway;

/// <summary>
/// Options for one <see cref="ImageStudioImageStage"/> execution. Everything the host (Uno)
/// resolves from configuration lives here so the stage stays config-free.
/// </summary>
/// <param name="MaxChunks">Safety bound on images generated per run (0 = all rows).</param>
public sealed record ImageStageOptions(
    int MaxChunks = 0,
    int Width = 1024,
    int Height = 1024,
    /// <summary>Monthly spend cap in USD for the image category; 0 disables the check.</summary>
    double MonthlyCapUsd = 0);

/// <summary>
/// Per-project image context the stage needs: where images live, where the scene-cue
/// sidecar lives, and where generated images are copied for the UI/gallery. Resolved by
/// the host from configuration; the stage only touches the filesystem.
/// </summary>
/// <param name="ProjectId">Project the stage runs for.</param>
/// <param name="ImagesDir">
/// Per-project images directory (content-hash cache files land here; also the copy
/// target so the gallery/VideoExport can find stable per-chunk names).</param>
/// <param name="ProjectRootDir">
/// Project root directory holding the <c>scene_cues.json</c> sidecar and the output
/// folder for per-chunk copies (may equal <paramref name="ImagesDir"/> parent).</param>
public sealed record ImageProjectContext(int ProjectId, string ImagesDir, string ProjectRootDir);

/// <summary>
/// Scene cue as consumed by the image stage. Mirrors the sidecar record owned by
/// AudioNovelify.UI (SceneCueRecord); Gateway cannot reference UI, so the stage
/// deserializes into this shape instead.
/// </summary>
public sealed record ImageSceneCue(
    int SectionIndex,
    string Mood,
    string Ambience,
    string Location,
    IReadOnlyList<string> Characters,
    string? ImagePromptHint);

/// <summary>
/// Pluggable image stage (M2) backed by ImageStudio: for every script chunk it builds an
/// <see cref="ImagePrompt"/> from the scene-cue sidecar + character visual descriptions,
/// generates through the configured <see cref="IImageProvider"/> (cache-first via
/// <see cref="ImageCacheStore"/>), writes images under the per-project images directory,
/// copies stable per-chunk files into the output folder, and records spend in the shared
/// <see cref="CostLedger"/> under the 'image' category.
/// </summary>
/// <remarks>
/// Failure policy (per ImageStudio integration notes): one failed chunk never kills the
/// batch — the error is traced and the chunk is left un-imagined so a later run can retry
/// it. The stage fails only on whole-batch problems (e.g. cap denial, missing provider).
/// </remarks>
public sealed class ImageStudioImageStage : IImageStage
{
    private readonly IDbContextFactory<NovelDbContext> _dbFactory;
    private readonly IImageProvider _provider;
    private readonly Func<int, ImageProjectContext> _contextResolver;
    private readonly Func<IReadOnlyList<CharacterVisual>> _characterVisualsResolver;
    private readonly CostLedger _ledger;
    private readonly PromptBuilder _promptBuilder;
    private readonly ImageStageOptions _options;
    private readonly Func<string, IReadOnlyList<ImageSceneCue>?>? _sceneCueLoader;

    public ImageStudioImageStage(
        IDbContextFactory<NovelDbContext> dbFactory,
        IImageProvider provider,
        Func<int, ImageProjectContext> contextResolver,
        Func<IReadOnlyList<CharacterVisual>> characterVisualsResolver,
        CostLedger ledger,
        ImageStageOptions? options = null,
        PromptBuilder? promptBuilder = null,
        Func<string, IReadOnlyList<ImageSceneCue>?>? sceneCueLoader = null)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _contextResolver = contextResolver ?? throw new ArgumentNullException(nameof(contextResolver));
        _characterVisualsResolver = characterVisualsResolver
            ?? throw new ArgumentNullException(nameof(characterVisualsResolver));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _options = options ?? new ImageStageOptions();
        _promptBuilder = promptBuilder ?? new PromptBuilder();
        _sceneCueLoader = sceneCueLoader;
    }

    public PipelineStage Stage => PipelineStage.Images;

    public async Task<PipelineStageOutcome> ExecuteAsync(
        PipelineStageContext context,
        CancellationToken ct)
    {
        var projectContext = _contextResolver(context.ProjectId);
        if (string.IsNullOrWhiteSpace(projectContext.ImagesDir))
            throw new InvalidOperationException(
                $"No images directory configured for project {context.ProjectId}.");

        await ApplyMonthlyCapIfNeededAsync(projectContext, ct);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = db.ScriptRows
            .AsNoTracking()
            .Where(r => r.ProjectId == context.ProjectId)
            .OrderBy(r => r.Id);
        var chunks = await query.ToListAsync(ct);

        if (_options.MaxChunks > 0 && chunks.Count > _options.MaxChunks)
            chunks = chunks.Take(_options.MaxChunks).ToList();

        if (chunks.Count == 0)
            return PipelineStageOutcome.Success;

        var visuals = _characterVisualsResolver();
        var cues = LoadSceneCues(projectContext);
        var cache = new ImageCacheStore(projectContext.ImagesDir);

        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                await GenerateChunkAsync(chunk, visuals, cues, cache, projectContext, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Integration-notes failure policy: isolate per-chunk failures.
                System.Diagnostics.Trace.TraceWarning(
                    $"Image stage: chunk {chunk.Id} failed ({_provider.Name}): {ex.Message}");
            }
        }

        return PipelineStageOutcome.Success;
    }

    private async Task GenerateChunkAsync(
        ScriptRow chunk,
        IReadOnlyList<CharacterVisual> visuals,
        IReadOnlyList<ImageSceneCue> cues,
        ImageCacheStore cache,
        ImageProjectContext projectContext,
        CancellationToken ct)
    {
        var cue = cues.FirstOrDefault(c =>
            chunk.ChapterIndex.HasValue && c.SectionIndex == chunk.ChapterIndex.Value);
        var prompt = BuildPrompt(chunk, cue, visuals);

        var request = new ImageRequest
        {
            Prompt = prompt,
            NegativePrompt = _promptBuilder.BuildNegativePrompt(),
            Width = _options.Width,
            Height = _options.Height,
            Seed = DeriveSeed(chunk.Id),
            CacheTag = $"chunk-{chunk.Id}",
            ReferenceImagePath = ResolveReferenceImagePath(chunk, visuals),
        };

        var outcome = await cache.GetOrGenerateAsync(_provider, request, ct);

        var stablePath = CopyToStableName(outcome.Path, projectContext, chunk.Id);

        if (!outcome.FromCache)
            await RecordCostAsync(projectContext, chunk, stablePath, ct);

        System.Diagnostics.Trace.TraceInformation(
            $"Image stage: chunk {chunk.Id} -> {stablePath}{(outcome.FromCache ? " (cache hit)" : string.Empty)}");
    }

    /// <summary>
    /// Builds the image prompt for one chunk: scene direction from the scene cue
    /// (location/ambience/mood + image-prompt hint) plus the verbatim character
    /// description block from PromptBuilder.
    /// </summary>
    internal string BuildPrompt(ScriptRow chunk, ImageSceneCue? cue, IReadOnlyList<CharacterVisual> visuals)
    {
        var scene = new SceneChunkInfo(
            chunk.Speaker ?? string.Empty,
            chunk.Text ?? string.Empty,
            chunk.Emotion ?? string.Empty,
            chunk.Intensity);

        var prompt = _promptBuilder.Build(scene, visuals);

        if (cue is not null)
        {
            var cueLines = new List<string>();
            if (!string.IsNullOrWhiteSpace(cue.Location))
                cueLines.Add($"Setting: {cue.Location.Trim()}.");
            if (!string.IsNullOrWhiteSpace(cue.Ambience))
                cueLines.Add($"Ambience: {cue.Ambience.Trim()}.");
            if (!string.IsNullOrWhiteSpace(cue.Mood))
                cueLines.Add($"Mood: {cue.Mood.Trim()}.");
            if (!string.IsNullOrWhiteSpace(cue.ImagePromptHint))
                cueLines.Add(cue.ImagePromptHint.Trim());

            if (cueLines.Count > 0)
                prompt = prompt + "\n" + string.Join("\n", cueLines);
        }

        return prompt;
    }

    /// <summary>
    /// Deterministic seed for reproducible local (ComfyUI) regeneration. Gemini ignores
    /// seeds; consistency there comes from the reference image + verbatim description.
    /// </summary>
    internal static long DeriveSeed(int chunkId) =>
        (long)((uint)chunkId * 2654435761u) % int.MaxValue;

    private async Task RecordCostAsync(
        ImageProjectContext projectContext,
        ScriptRow chunk,
        string stablePath,
        CancellationToken ct)
    {
        double? estimate = null;
        try
        {
            var usage = new CostUsage("image", 1);
            estimate = ProviderPriceTable.Default.Estimate(LedgerProvider, LedgerModel, usage);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Image cost estimate failed: {ex.Message}");
        }

        var entry = new CostEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            Category = CostCategories.Image,
            Provider = LedgerProvider,
            Model = LedgerModel,
            Usage = new CostUsage("image", 1),
            EstimatedCost = estimate ?? 0,
            ProjectId = projectContext.ProjectId.ToString(),
            ContentKey = $"image-chunk-{chunk.Id}",
        };

        await _ledger.AppendAsync(entry, ct);
    }

    private string LedgerModel => _provider switch
    {
        GoogleImageProvider => GoogleImageProvider.DefaultModel,
        ComfyUiImageProvider => "txt2img",
        _ => _provider.Name,
    };

    /// <summary>
    /// Ledger provider key. Uses the short price-table keys ('google', 'local') so the
    /// built-in estimates apply; falls back to the provider's own Name for custom ones.
    /// </summary>
    private string LedgerProvider => _provider switch
    {
        GoogleImageProvider => "google",
        ComfyUiImageProvider => "local",
        _ => _provider.Name,
    };

    private async Task ApplyMonthlyCapIfNeededAsync(ImageProjectContext projectContext, CancellationToken ct)
    {
        if (_options.MonthlyCapUsd <= 0)
            return;

        var read = await _ledger.ReadAllAsync(ct);
        var monthStart = DateTime.UtcNow.ToString("yyyy-MM");
        var monthImageSpend = read.Entries
            .Where(e => e.Category == CostCategories.Image
                && e.Timestamp.ToUniversalTime().ToString("yyyy-MM") == monthStart)
            .Sum(e => e.EstimatedCost);

        // No per-image price is hard-asserted here: the cap warns when already exceeded
        // (no silent spend — the roadmap's standing rule), it never blocks the batch.
        if (monthImageSpend >= _options.MonthlyCapUsd)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"Image stage: project {projectContext.ProjectId} month-to-date image spend " +
                $"({monthImageSpend:F4} USD) already exceeds the configured cap ({_options.MonthlyCapUsd:F2} USD).");
        }
    }

    /// <summary>
    /// Copies the cache file to a stable per-chunk name in the project output folder
    /// (<c>{chunkId:D4}.png</c>) so the gallery and VideoExport can find images without
    /// recomputing the cache hash. Never overwrites a different image with an empty one;
    /// identical re-generations simply rewrite the same content.
    /// </summary>
    internal static string CopyToStableName(
        string cachedPath,
        ImageProjectContext projectContext,
        int chunkId)
    {
        var outputDir = Path.Combine(projectContext.ProjectRootDir, "images");
        Directory.CreateDirectory(outputDir);
        var target = Path.Combine(outputDir, $"{chunkId:D4}.png");
        if (!File.Exists(cachedPath))
            return target;

        File.Copy(cachedPath, target, overwrite: true);
        return target;
    }

    private IReadOnlyList<ImageSceneCue> LoadSceneCues(ImageProjectContext projectContext)
    {
        if (_sceneCueLoader is not null)
            return _sceneCueLoader(projectContext.ProjectRootDir) ?? [];

        var path = Path.Combine(projectContext.ProjectRootDir, "scene_cues.json");
        if (!File.Exists(path))
            return [];

        try
        {
            var json = File.ReadAllText(path);
            return System.Text.Json.JsonSerializer.Deserialize<List<SceneCueRecordJson>>(json)
                       ?.Select(c => new ImageSceneCue(
                               c.SectionIndex,
                               c.Mood,
                               c.Ambience,
                               c.Location,
                               c.Characters ?? [],
                               c.ImagePromptHint))
                       .ToList()
                   ?? [];
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            // Corrupt sidecar: no cues, never a hard failure.
            System.Diagnostics.Trace.TraceWarning($"Image stage: scene cue sidecar '{path}' unreadable: {ex.Message}");
            return [];
        }
    }

    private string? ResolveReferenceImagePath(ScriptRow chunk, IReadOnlyList<CharacterVisual> visuals)
    {
        // Reference portraits are a Gemini-lane feature; the stage does not know the
        // provider's capabilities beyond the interface, so hosts that have character
        // sheets can extend this later. v1: nothing to resolve.
        return null;
    }

    /// <summary>Loose sidecar DTO (the record shape is owned by AudioNovelify.UI).</summary>
    private sealed class SceneCueRecordJson
    {
        public int SectionIndex { get; set; }
        public string Mood { get; set; } = "";
        public string Ambience { get; set; } = "";
        public string Location { get; set; } = "";
        public List<string>? Characters { get; set; }
        public string? ImagePromptHint { get; set; }
    }
}