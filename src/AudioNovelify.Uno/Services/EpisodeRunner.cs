using AudioNovelify.AnnotationStudio;
using AudioNovelify.CostStudio;
using AudioNovelify.Gateway;
using AudioNovelify.ImageStudio;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Series;
using AudioNovelify.SoundStage;
using AudioNovelify.UI;
using AudioNovelify.VisualExport;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Uno.Services;

/// <summary>
/// What the one-click episode writes beside the project's other outputs. Filenames
/// follow the Result screen's conventions ({name}_mixed.wav, {name}.mp4, {name}.srt)
/// so the two surfaces never disagree about where outputs live.
/// </summary>
public sealed record EpisodeOutputs(
    string MixedWav,
    string ImagesDir,
    string Mp4,
    string Srt)
{
    /// <summary>Builds the canonical output set for a project.</summary>
    public static EpisodeOutputs For(string projectsDir, string exportsDir, string projectName, int projectId)
    {
        var safe = StoragePaths.SanitizeFileName(projectName, $"project_{projectId}");
        return new EpisodeOutputs(
            MixedWav: Path.Combine(exportsDir, $"{safe}_mixed.wav"),
            ImagesDir: Path.Combine(StoragePaths.ProjectRootDir(projectsDir, projectId), "images"),
            Mp4: Path.Combine(exportsDir, $"{safe}.mp4"),
            Srt: Path.Combine(exportsDir, $"{safe}.srt"));
    }
}

/// <summary>Outcome of one <see cref="EpisodeRunner"/> execution.</summary>
public enum EpisodeRunOutcome
{
    /// <summary>Every planned stage completed.</summary>
    Completed,

    /// <summary>The run was cancelled; completed stages keep their checkpoints.</summary>
    Cancelled,

    /// <summary>A stage failed (after retries); the next run resumes from that stage.</summary>
    Failed,
}

/// <summary>Per-stage progress event for the Episode UI.</summary>
public sealed record EpisodeStageEvent(
    PipelineStage Stage,
    EpisodeStageStatus Status,
    int Attempt,
    string? Error = null);

public enum EpisodeStageStatus
{
    Running,
    Completed,
    Failed,
}

/// <summary>
/// Options for one episode run. <see cref="MonthlyCapUsd"/> is checked against the
/// ledger before the run spends anything; <see cref="TtsCompletion"/> and
/// <see cref="TtsRender"/> are the test seam for the TTS stage (production leaves
/// both null and supplies the shared RenderQueue instead).
/// </summary>
public sealed record EpisodeRunOptions(
    EpisodeStagePlan Stages,
    double MonthlyCapUsd = 0,
    TaskCompletionSource<bool>? TtsCompletion = null,
    Func<int, IReadOnlyList<int>, CancellationToken, Task>? TtsRender = null);

/// <summary>
/// One-click episode orchestrator (ROADMAP M2 exit criterion). Chains the existing
/// pipeline stages sequentially against a persisted PipelineRunner run so a failed or
/// cancelled episode resumes from the first stage that did not complete instead of
/// restarting: annotate (SectionAnnotationRunner, per-section + scene-cue sidecar),
/// tts (RenderQueue worker pool or injected render), mix (SoundStage AudioMixer),
/// images (ImageStudio stage), video (VisualExport MP4 + SRT sidecar). Cancellation
/// flows end-to-end; every stage transition raises <see cref="StageEvent"/>. The
/// monthly cost cap is re-checked here before spend so a run that outlived its UI
/// preflight pauses rather than spending silently (no silent spend).
/// </summary>
public sealed class EpisodeRunner
{
    private readonly IDbContextFactory<NovelDbContext> _dbFactory;
    private readonly ProjectStore _projects;
    private readonly ConfigurationStore _config;
    private readonly string _projectsDir;
    private readonly string _wavDir;
    private readonly string _exportsDir;
    private readonly string _dataDir;
    private readonly string _projectName;
    private readonly ILlmCompletionClient? _llm;
    private readonly Func<EpisodeCostEstimateInputs>? _costInputsResolver;
    private readonly IEpisodeCostLedger? _ledger;
    private readonly double _monthlyCapUsd;
    private readonly RenderQueue? _queue;
    private readonly Func<MoodLibrary>? _moodLibraryResolver;
    private readonly FfmpegRunner? _ffmpeg;
    private readonly IFfmpegLocator? _ffmpegLocator;
    private readonly Func<IImageProvider?>? _imageProviderResolver;
    private readonly Func<ImageGenerationService>? _imageServiceResolver;

    /// <summary>Raised for every stage transition (started/completed/failed).</summary>
    public event Action<EpisodeStageEvent>? StageEvent;

    public EpisodeRunner(
        IDbContextFactory<NovelDbContext> dbFactory,
        ProjectStore projects,
        ConfigurationStore config,
        string projectsDir,
        string projectName,
        string? exportsDir = null,
        string? wavDir = null,
        string? dataDir = null,
        ILlmCompletionClient? llm = null,
        Func<EpisodeCostEstimateInputs>? costInputsResolver = null,
        IEpisodeCostLedger? ledger = null,
        double monthlyCapUsd = 0,
        RenderQueue? queue = null,
        Func<MoodLibrary>? moodLibraryResolver = null,
        FfmpegRunner? ffmpeg = null,
        IFfmpegLocator? ffmpegLocator = null,
        Func<IImageProvider?>? imageProviderResolver = null,
        Func<ImageGenerationService>? imageServiceResolver = null)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _projectsDir = projectsDir ?? throw new ArgumentNullException(nameof(projectsDir));
        _projectName = projectName ?? string.Empty;
        _exportsDir = exportsDir ?? StoragePaths.ProjectExportsDir(projectsDir, 0);
        _dataDir = dataDir ?? projectsDir;
        _wavDir = wavDir ?? StoragePaths.ProjectWavDir(projectsDir, 0);
        _llm = llm;
        _costInputsResolver = costInputsResolver;
        _ledger = ledger;
        _monthlyCapUsd = monthlyCapUsd;
        _queue = queue;
        _moodLibraryResolver = moodLibraryResolver;
        _ffmpeg = ffmpeg;
        _ffmpegLocator = ffmpegLocator;
        _imageProviderResolver = imageProviderResolver;
        _imageServiceResolver = imageServiceResolver;
    }

    /// <summary>
    /// Runs the episode for <paramref name="projectId"/>. Returns when every planned
    /// stage is done, a stage failed, or cancellation was requested. Completed stages
    /// checkpoint in the database, so re-invoking <see cref="ResumeAsync"/> (or a new
    /// run after a crash) picks up from the first stage that did not complete instead
    /// of redoing finished work. Throws <see cref="EpisodeCostCapException"/> when the
    /// estimate alone exceeds the configured monthly cap.
    /// </summary>
    public async Task<EpisodeRunOutcome> RunAsync(
        int projectId,
        EpisodeRunOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ct.ThrowIfCancellationRequested();

        var (runId, outcome) = await ExecuteAsync(projectId, options, runId: null, ct);
        return outcome;
    }

    /// <summary>
    /// Resumes a previous episode run (same stage checkpoints) after a failure or
    /// cancellation. Pass the run id returned by the failed invocation; stages already
    /// marked done are skipped by the pipeline runner.
    /// </summary>
    public async Task<EpisodeRunOutcome> ResumeAsync(
        int runId,
        EpisodeRunOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ct.ThrowIfCancellationRequested();

        var (_, outcome) = await ExecuteAsync(0, options, runId, ct);
        return outcome;
    }

    /// <summary>
    /// Resume overload for callers that know the project: stage construction and the
    /// cost gate both key off the project id, so resume must pass it too.
    /// </summary>
    public async Task<EpisodeRunOutcome> ResumeAsync(
        int projectId,
        int runId,
        EpisodeRunOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ct.ThrowIfCancellationRequested();

        var (_, outcome) = await ExecuteAsync(projectId, options, runId, ct);
        return outcome;
    }

    private async Task<(int RunId, EpisodeRunOutcome Outcome)> ExecuteAsync(
        int projectId,
        EpisodeRunOptions options,
        int? runId,
        CancellationToken ct)
    {
        // Cap gate before spend: the UI preflight ran minutes ago and the ledger may
        // have moved underneath it. Warn is traced and proceeds; Deny refuses the run.
        if (_ledger is not null && _monthlyCapUsd > 0 && _costInputsResolver is not null)
        {
            var estimate = EpisodeCostPreflight.Estimate(_costInputsResolver());
            var gate = await _ledger.WouldExceedAsync(_monthlyCapUsd, estimate.EstimatedCostUsd, ct);
            if (gate.Decision == CapDecision.Deny)
                throw new EpisodeCostCapException(
                    $"Episode blocked: the estimated spend (${estimate.EstimatedCostUsd:F2}) alone exceeds " +
                    $"the monthly cap (${_monthlyCapUsd:F2}); month-to-date spend is ${gate.MonthToDateSpend:F2}.");
            if (gate.Decision == CapDecision.Warn)
                System.Diagnostics.Trace.TraceWarning(
                    $"Episode cap warning: projected ${gate.ProjectedTotal:F2} exceeds cap ${gate.MonthlyCap:F2}.");
        }

        var stages = BuildStageList(runId ?? projectId, options, ct);
        var runner = new PipelineRunner(_dbFactory, stages);
        var effectiveRunId = runId ?? await runner.CreateRunAsync(projectId, ct);

        var progress = new ForwardingProgress();
        if (options.Stages.Annotate) progress.ActiveStages.Add(PipelineStage.Annotate);
        if (options.Stages.Tts) progress.ActiveStages.Add(PipelineStage.Tts);
        if (options.Stages.Mix) progress.ActiveStages.Add(PipelineStage.Mix);
        if (options.Stages.Images) progress.ActiveStages.Add(PipelineStage.Images);
        if (options.Stages.Video) progress.ActiveStages.Add(PipelineStage.Video);
        progress.StageObserved += evt => StageEvent?.Invoke(evt);

        var pipelineOptions = new PipelineRunOptions(
            Stages: PipelineRunner.DefaultStages,
            Retry: new PipelineRetryPolicy(Retries: 0),
            Progress: progress);

        // Cancellation must surface as an outcome, not an exception: PipelineRunner
        // lets OperationCanceledException escape its stage loop on cancel.
        try
        {
            var ok = await runner.RunAsync(effectiveRunId, pipelineOptions, ct);
            return (effectiveRunId, ok
                ? EpisodeRunOutcome.Completed
                : ct.IsCancellationRequested ? EpisodeRunOutcome.Cancelled : EpisodeRunOutcome.Failed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (effectiveRunId, EpisodeRunOutcome.Cancelled);
        }
    }

    // ---- Stage construction ---------------------------------------------------

    private List<IPipelineStage> BuildStageList(int projectId, EpisodeRunOptions options, CancellationToken ct)
    {
        var exportsDir = StoragePaths.ProjectExportsDir(_projectsDir, projectId);
        var wavDir = StoragePaths.ProjectWavDir(_projectsDir, projectId);
        var imagesDir = Path.Combine(StoragePaths.ProjectRootDir(_projectsDir, projectId), "images");
        var outputs = EpisodeOutputs.For(_projectsDir, exportsDir, _projectName, projectId);

        IPipelineStage Pick(bool enabled, IPipelineStage real, IPipelineStage noOp) =>
            enabled ? real : new SilentStage(noOp.Stage, noOp);

        return
        [
            new SilentStage(PipelineStage.Parse, new NoOpParseStage()),
            Pick(options.Stages.Annotate,
                new AnnotateStage(_dbFactory, _projects, _config, _llm, _projectsDir, ct),
                new NoOpAnnotateStage()),
            new SilentStage(PipelineStage.Cast, new NoOpCastStage()),
            options.Stages.Tts
                ? new EpisodeTtsStage(_dbFactory, _config, _queue, wavDir, options, projectId,
                    new AudioNovelify.Core.PronunciationDictionaryStore(Path.Combine(_dataDir, "pronunciation")))
                : new SilentStage(PipelineStage.Tts, new SkippedTtsStage()),
            Pick(options.Stages.Mix,
                new MixStage(_dbFactory, _projects, wavDir, outputs, _moodLibraryResolver),
                new NoOpMixStage()),
            options.Stages.Images
                ? BuildImageStage(projectId)
                : new SilentStage(PipelineStage.Images, new NoOpImageStage()),
            Pick(options.Stages.Video,
                new VideoStage(_projects, _config, wavDir, outputs, _ffmpeg, _ffmpegLocator),
                new NoOpVideoStage()),
        ];
    }

    /// <summary>
    /// Marks a stage the user toggled off (or a parse/cast placeholder) as invisible
    /// to progress reporting: the pipeline row still checkpoints as done, but the UI
    /// and tests never see Running/Completed events for it.
    /// </summary>
    private sealed class SilentStage(PipelineStage stage, IPipelineStage inner) : IPipelineStage
    {
        public PipelineStage Stage { get; } = stage;

        public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct) =>
            inner.ExecuteAsync(context, ct);
    }

    private IPipelineStage BuildImageStage(int projectId)
    {
        var provider = _imageProviderResolver?.Invoke();
        if (provider is null)
            return new NoOpImageStage();

        // Same construction as the host's image entry point: config-driven provider,
        // shared cost ledger, per-project image dir.
        var service = _imageServiceResolver?.Invoke()
            ?? new ImageGenerationService(_dbFactory, _config, _projectsDir, _dataDir);
        return service.BuildStage(projectId, provider);
    }

    // ---- Annotate stage ---------------------------------------------------------

    /// <summary>
    /// Per-section annotation (attribution-first via SectionAnnotationRunner), saved
    /// through ProjectStore's diff-and-update replace (rendered audio and manual edits
    /// survive) plus the scene-cue sidecar the mix/image/video stages consume.
    /// </summary>
    private sealed class AnnotateStage : IPipelineStage
    {
        private readonly IDbContextFactory<NovelDbContext> _dbFactory;
        private readonly ProjectStore _projects;
        private readonly ConfigurationStore _config;
        private readonly ILlmCompletionClient? _llm;
        private readonly string _projectsDir;
        private readonly CancellationToken _ct;

        public AnnotateStage(
            IDbContextFactory<NovelDbContext> dbFactory,
            ProjectStore projects,
            ConfigurationStore config,
            ILlmCompletionClient? llm,
            string projectsDir,
            CancellationToken ct)
        {
            _dbFactory = dbFactory;
            _projects = projects;
            _config = config;
            _llm = llm;
            _projectsDir = projectsDir;
            _ct = ct;
        }

        public PipelineStage Stage => PipelineStage.Annotate;

        public async Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct)
        {
            if (_llm is null)
                throw new InvalidOperationException("No LLM client configured for the annotate stage.");

            var project = await _projects.GetProjectAsync(context.ProjectId, ct);
            if (project is null)
                throw new InvalidOperationException($"Project {context.ProjectId} not found.");
            if (string.IsNullOrWhiteSpace(project.SourceText))
                throw new InvalidOperationException("Project has no source text to annotate.");

            // Series memory (M3): a project bound to a series continues the saved
            // accumulator + cast of the previous volumes instead of annotating cold.
            // Seeding is add-only for cast rows and null when unbound/unstored, so
            // standalone projects take the identical fresh-accumulator path.
            var memory = new SeriesMemoryStore(_dbFactory);
            var seed = await memory.SeedAnnotationAsync(context.ProjectId, ct);

            var known = seed ?? new SceneSummaryAccumulator();
            known.AddCharacters((await _projects.GetCharactersAsync(context.ProjectId, _ct)).Select(c => c.Name));

            var runner = new SectionAnnotationRunner(_llm);
            var preamble = _config.AnnotatePromptPath;
            var state = await runner.AnnotateAsync(
                project.SourceText,
                AnnotationPromptBuilder.DefaultSystemPrompt,
                string.IsNullOrWhiteSpace(preamble) ? null : preamble,
                onProgress: null,
                useFullLlm: _config.UseFullLlmAnnotation,
                seedAccumulator: known,
                ct: _ct);
            var result = state.Result;

            if (result.Chunks.Count == 0)
                throw new InvalidOperationException("Annotation produced no chunks.");

            // No source text here: writing back the copy read before annotation could
            // overwrite edits saved while it ran.
            await _projects.ReplaceScriptAsync(context.ProjectId, result.Chunks, sourceText: null, _ct);

            var projectRoot = StoragePaths.ProjectRootDir(_projectsDir, context.ProjectId);
            await new SceneCueStore().SaveAsync(projectRoot, result.Cues, _ct);

            // Save the extended memory back so the NEXT volume seeds from this one.
            // Failure here must never fail the episode: the annotation itself is done.
            if (seed is not null && project.SeriesId is int seriesId)
            {
                try
                {
                    await memory.SaveMemoryAsync(seriesId, context.ProjectId, state.Accumulator, _ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or Microsoft.Data.Sqlite.SqliteException)
                {
                    System.Diagnostics.Trace.TraceWarning(
                        $"Episode annotate: series memory save failed for series {seriesId}: {ex.Message}");
                }
            }

            return PipelineStageOutcome.Success;
        }
    }

    // ---- TTS stage -----------------------------------------------------------------

    /// <summary>
    /// TTS stage: renders the project's non-done chunks. Production enqueues into the
    /// shared RenderQueue (the host's render loop is the worker pool) and waits for the
    /// job's completion signal so mix/images never run against missing audio. Tests
    /// inject <see cref="EpisodeRunOptions.TtsRender"/> (direct execution) or a
    /// completion signal (queue path).
    /// </summary>
    private sealed class EpisodeTtsStage : IPipelineStage
    {
        private readonly IDbContextFactory<NovelDbContext> _dbFactory;
        private readonly ConfigurationStore _config;
        private readonly RenderQueue? _queue;
        private readonly string _wavDir;
        private readonly EpisodeRunOptions _options;
        private readonly int _projectId;
        private readonly AudioNovelify.Core.PronunciationDictionaryStore _pronunciations;

        public EpisodeTtsStage(
            IDbContextFactory<NovelDbContext> dbFactory,
            ConfigurationStore config,
            RenderQueue? queue,
            string wavDir,
            EpisodeRunOptions options,
            int projectId,
            AudioNovelify.Core.PronunciationDictionaryStore pronunciations)
        {
            _pronunciations = pronunciations;
            _dbFactory = dbFactory;
            _config = config;
            _queue = queue;
            _wavDir = wavDir;
            _options = options;
            _projectId = projectId;
        }

        public PipelineStage Stage => PipelineStage.Tts;

        public async Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var chunkIds = await db.ScriptRows
                .AsNoTracking()
                .Where(r => r.ProjectId == context.ProjectId && r.Status != "done")
                .Select(r => r.Id)
                .ToListAsync(ct);

            if (chunkIds.Count == 0)
                return PipelineStageOutcome.Success;

            if (_options.TtsRender is not null)
            {
                await _options.TtsRender(context.ProjectId, chunkIds, ct);
                return PipelineStageOutcome.Success;
            }

            var ttsOptions = new TtsOptions(
                _config.TtsProvider, "cloud", "English",
                string.IsNullOrWhiteSpace(_config.Voice) ? "coral" : _config.Voice, null);

            if (_queue is not null)
            {
                var completion = _options.TtsCompletion
                    ?? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _queue.Enqueue(new RenderJob(chunkIds, ttsOptions, ProjectId: context.ProjectId, WavDir: _wavDir, Completion: completion, Cancellation: ct));

                var finished = await Task.WhenAny(completion.Task, Task.Delay(Timeout.Infinite, ct));
                if (finished != completion.Task)
                    throw new OperationCanceledException(ct);
                await completion.Task; // Surfaces a cancelled or failed render job.
                return PipelineStageOutcome.Success;
            }

            // No queue and no injected render: direct in-process BatchRenderer path.
            var http = new HttpClient();
            try
            {
                var tts = new TtsGateway(http, () => new TtsProviderSettings(
                    TtsProviderSettings.ParseProvider(_config.TtsProvider),
                    _config.TtsBaseUrl, _config.TtsApiKey, _config.TtsModel, _config.Voice));
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var job = new RenderJob(chunkIds, ttsOptions, ProjectId: context.ProjectId, WavDir: _wavDir, Completion: completion);
                var renderer = new BatchRenderer(tts, _dbFactory, _wavDir)
                {
                    Pronunciations = _pronunciations,
                };
                await renderer.RenderPendingAsync(job, new SilentRenderProgress(), maxWorkers: 4, ct: ct);
                completion.TrySetResult(true);
                return PipelineStageOutcome.Success;
            }
            finally
            {
                http.Dispose();
            }
        }

        private sealed class SilentRenderProgress : IRenderProgress
        {
            public void Report(int chunkId, string status, int done, int total) { }
        }
    }

    /// <summary>TTS toggled off: the stage succeeds without rendering.</summary>
    private sealed class SkippedTtsStage : IPipelineStage
    {
        public PipelineStage Stage => PipelineStage.Tts;

        public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct) =>
            Task.FromResult(PipelineStageOutcome.Success);
    }

    // ---- Mix stage --------------------------------------------------------------------

    /// <summary>
    /// BGM mix stage (SoundStage): mixes the rendered chunk wavs with the mood library
    /// into the episode's mixed wav. An empty/missing library degrades to voice-only;
    /// missing chunk wavs are skipped, never crash the mix.
    /// </summary>
    private sealed class MixStage : IPipelineStage
    {
        private readonly IDbContextFactory<NovelDbContext> _dbFactory;
        private readonly ProjectStore _projects;
        private readonly string _wavDir;
        private readonly EpisodeOutputs _outputs;
        private readonly Func<MoodLibrary>? _moodLibraryResolver;

        public MixStage(
            IDbContextFactory<NovelDbContext> dbFactory,
            ProjectStore projects,
            string wavDir,
            EpisodeOutputs outputs,
            Func<MoodLibrary>? moodLibraryResolver)
        {
            _dbFactory = dbFactory;
            _projects = projects;
            _wavDir = wavDir;
            _outputs = outputs;
            _moodLibraryResolver = moodLibraryResolver;
        }

        public PipelineStage Stage => PipelineStage.Mix;

        public async Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct)
        {
            var rows = await _projects.GetScriptRowsAsync(context.ProjectId, ct);
            var clips = rows
                .Select(r => new RenderedClip(r.Id, Path.Combine(_wavDir, $"chunk_{r.Id:D4}.wav"), 0, r.Text, r.Speaker))
                .Where(c => File.Exists(c.WavPath))
                .ToList();
            if (clips.Count == 0)
                throw new InvalidOperationException("No rendered wav files to mix; run the TTS stage first.");

            var durations = OutputPlan.ComputeDurationsMs(clips);
            var tracks = OutputPlan.BuildVoiceTracks(clips, cues: null, durations);

            var mixer = new AudioMixer(_moodLibraryResolver?.Invoke());
            Directory.CreateDirectory(Path.GetDirectoryName(_outputs.MixedWav)!);
            await Task.Run(() => mixer.Mix(tracks, _outputs.MixedWav), ct);
            return PipelineStageOutcome.Success;
        }
    }

    // ---- Video stage --------------------------------------------------------------------

    /// <summary>
    /// Video stage (VisualExport): SRT sidecar from the same timeline math, then the
    /// slideshow MP4 from scene images + the mixed narration. Fails when no narration
    /// wav exists (mix off and no merge) or ffmpeg reports a non-zero exit.
    /// </summary>
    private sealed class VideoStage : IPipelineStage
    {
        private readonly ProjectStore _projects;
        private readonly ConfigurationStore _config;
        private readonly string _wavDir;
        private readonly EpisodeOutputs _outputs;
        private readonly FfmpegRunner? _ffmpeg;
        private readonly IFfmpegLocator? _locator;

        public VideoStage(
            ProjectStore projects,
            ConfigurationStore config,
            string wavDir,
            EpisodeOutputs outputs,
            FfmpegRunner? ffmpeg,
            IFfmpegLocator? locator)
        {
            _projects = projects;
            _config = config;
            _wavDir = wavDir;
            _outputs = outputs;
            _ffmpeg = ffmpeg;
            _locator = locator;
        }

        public PipelineStage Stage => PipelineStage.Video;

        public async Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct)
        {
            var rows = await _projects.GetScriptRowsAsync(context.ProjectId, ct);
            var clips = rows
                .Select(r => new RenderedClip(r.Id, Path.Combine(_wavDir, $"chunk_{r.Id:D4}.wav"), 0, r.Text, r.Speaker))
                .Where(c => File.Exists(c.WavPath))
                .ToList();
            if (clips.Count == 0)
                throw new InvalidOperationException("No rendered wavs for the video scene timeline.");

            // SRT first: pure math, no ffmpeg needed.
            var chunks = rows
                .Select(r => new AudioNovelify.Core.ScriptChunk(
                    r.Id, r.Speaker, r.Text, r.Emotion, r.Intensity, r.Instruct, r.Status, r.PauseAfterMs))
                .ToList();
            var allDurations = OutputPlan.ComputeDurationsMs(
                rows.Select(r => new RenderedClip(r.Id, Path.Combine(_wavDir, $"chunk_{r.Id:D4}.wav"), 0, r.Text, r.Speaker)).ToList());
            var srt = SrtExportPlanner.BuildSrt(chunks, allDurations);
            Directory.CreateDirectory(Path.GetDirectoryName(_outputs.Srt)!);
            await File.WriteAllTextAsync(_outputs.Srt, srt, ct);

            // Narration: prefer the mixed wav (BGM bed); fall back to the plain merge
            // beside it ({name}_mixed.wav -> {name}.wav, the Result screen's master).
            var mergedWav = Path.Combine(
                Path.GetDirectoryName(_outputs.MixedWav) ?? ".",
                Path.GetFileNameWithoutExtension(_outputs.MixedWav).Replace("_mixed", string.Empty, StringComparison.Ordinal) + ".wav");
            var audioWav = File.Exists(_outputs.MixedWav) ? _outputs.MixedWav
                : File.Exists(mergedWav) ? mergedWav
                : null;
            if (audioWav is null)
                throw new InvalidOperationException(
                    "No mixed or merged narration wav found; enable the mix stage or merge audio before the video stage.");

            var durations = OutputPlan.ComputeDurationsMs(clips);
            var imageProvider = new FolderSceneImageProvider(_outputs.ImagesDir);
            var sceneChunks = clips
                .Select(c => new AudioNovelify.Core.ScriptChunk(
                    c.RowId, c.Speaker ?? string.Empty, c.Text,
                    Emotion: "neutral", Intensity: 0, Instruct: string.Empty, Status: "done"))
                .ToList();
            var starts = AudioNovelify.Core.Timeline.ComputeStarts(sceneChunks, durations);

            var scenes = new List<SceneInput>(clips.Count);
            for (var i = 0; i < clips.Count; i++)
            {
                scenes.Add(new SceneInput(
                    Text: string.IsNullOrWhiteSpace(clips[i].Text) ? $"Chunk {clips[i].RowId}" : clips[i].Text,
                    ImagePath: imageProvider.ResolveImage(clips[i].RowId) ?? string.Empty,
                    StartMs: starts[i],
                    DurationMs: Math.Max(1, durations[i]),
                    Speaker: clips[i].Speaker));
            }

            var exporter = new VideoExportService(_ffmpeg ?? new FfmpegRunner(), _locator);
            var request = new VideoExportRequest(
                scenes, audioWav, _outputs.Mp4,
                Options: new VideoExportOptions(_outputs.Mp4, BubbleFontPath: null));
            var result = await exporter.ExportAsync(request, ct);
            if (result.Run.ExitCode != 0)
                throw new InvalidOperationException(
                    $"ffmpeg video export failed (exit {result.Run.ExitCode}): {result.Run.StdErr}");

            return PipelineStageOutcome.Success;
        }
    }

    // ---- Progress forwarding ---------------------------------------------------------

    private sealed class ForwardingProgress : IPipelineProgress
    {
        public event Action<EpisodeStageEvent>? StageObserved;

        /// <summary>Stages whose events are forwarded; everything else is silent.</summary>
        public ISet<PipelineStage> ActiveStages { get; } = new HashSet<PipelineStage>();

        public void StageStarted(PipelineStage stage, int attempt)
        {
            if (ActiveStages.Contains(stage))
                StageObserved?.Invoke(new EpisodeStageEvent(stage, EpisodeStageStatus.Running, attempt));
        }

        public void StageCompleted(PipelineStage stage)
        {
            if (ActiveStages.Contains(stage))
                StageObserved?.Invoke(new EpisodeStageEvent(stage, EpisodeStageStatus.Completed, 0));
        }

        public void StageFailed(PipelineStage stage, Exception error)
        {
            if (ActiveStages.Contains(stage))
                StageObserved?.Invoke(new EpisodeStageEvent(stage, EpisodeStageStatus.Failed, 0, error.Message));
        }
    }
}

/// <summary>
/// Thrown when the episode's estimated spend alone exceeds the monthly cost cap; the
/// run refuses to start (CostStudio's cap verdicts are advisory, the runner decides).
/// </summary>
public sealed class EpisodeCostCapException(string message) : Exception(message);