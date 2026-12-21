using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Gateway;

/// <summary>
/// Per-stage retry policy: <paramref name="Retries"/> additional attempts after the first
/// failure, with <see cref="RetryDelay"/> as the base backoff between attempts
/// (attempt N waits RetryDelay * 2^(N-1), capped at <see cref="MaxRetryDelay"/>).
/// </summary>
public sealed record PipelineRetryPolicy(int Retries = 2, TimeSpan RetryDelay = default, TimeSpan MaxRetryDelay = default)
{
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan DefaultMaxRetryDelay = TimeSpan.FromSeconds(10);

    public TimeSpan EffectiveRetryDelay => RetryDelay <= TimeSpan.Zero ? DefaultRetryDelay : RetryDelay;
    public TimeSpan EffectiveMaxRetryDelay => MaxRetryDelay <= TimeSpan.Zero ? DefaultMaxRetryDelay : MaxRetryDelay;

    public TimeSpan BackoffFor(int attempt)
    {
        var ms = EffectiveRetryDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, attempt - 1));
        return TimeSpan.FromMilliseconds(Math.Min(ms, EffectiveMaxRetryDelay.TotalMilliseconds));
    }
}

/// <summary>Options for one <see cref="PipelineRunner"/> execution.</summary>
public sealed record PipelineRunOptions(
    /// <summary>Stage order; defaults to the canonical sequential order.</summary>
    IReadOnlyList<PipelineStage>? Stages = null,
    /// <summary>Default retry policy applied to every stage without an override.</summary>
    PipelineRetryPolicy? Retry = null,
    /// <summary>Per-stage retry policy overrides.</summary>
    IReadOnlyDictionary<PipelineStage, PipelineRetryPolicy>? RetryOverrides = null,
    /// <summary>TTS render options used by the TtsStage.</summary>
    TtsOptions? TtsOptions = null,
    /// <summary>Wav output directory for the TTS stage; falls back to the runner default.</summary>
    string? WavDir = null,
    /// <summary>Chunk ids to render in the TTS stage; defaults to all non-done rows of the project.</summary>
    IReadOnlyList<int>? ChunkIds = null,
    /// <summary>Progress sink for stage events; defaults to a no-op.</summary>
    IPipelineProgress? Progress = null);

/// <summary>
/// Sequential, durable pipeline runner (M0 backbone). NO workflow framework: stages run
/// in order against persisted pipeline_runs/pipeline_stages rows, so a crashed or restarted
/// app resumes from the first stage that did not complete. Each stage gets a retry policy
/// (default 2 retries with exponential backoff), honours cancellation, and reports progress.
/// The TTS stage delegates to BatchRenderer (direct execution) or the shared RenderQueue
/// (the queue's consumer is its worker pool - the stage never wraps a queue in a queue).
/// </summary>
public sealed class PipelineRunner
{
    public static readonly IReadOnlyList<PipelineStage> DefaultStages =
    [
        PipelineStage.Parse,
        PipelineStage.Annotate,
        PipelineStage.Cast,
        PipelineStage.Tts,
        PipelineStage.Mix,
        PipelineStage.Images,
        PipelineStage.Video,
    ];

    private readonly IDbContextFactory<NovelDbContext> _dbFactory;
    private readonly IReadOnlyDictionary<PipelineStage, IPipelineStage> _stages;
    private readonly string _defaultWavDir;
    private readonly RenderQueue? _queue;
    private readonly int _maxTtsWorkers;

    /// <summary>
    /// Factory mode: stages are supplied explicitly; the TTS stage uses BatchRenderer and
    /// the shared RenderQueue (its consumer becomes the worker pool).
    /// </summary>
    public PipelineRunner(
        IDbContextFactory<NovelDbContext> dbFactory,
        TtsGateway tts,
        string defaultWavDir,
        RenderQueue? queue = null,
        IMixStage? mix = null,
        IImageStage? image = null,
        IVideoStage? video = null,
        int maxTtsWorkers = 4)
    {
        _dbFactory = dbFactory;
        _defaultWavDir = defaultWavDir;
        _queue = queue;
        _maxTtsWorkers = Math.Max(1, maxTtsWorkers);
        _stages = BuildStageMap(dbFactory, tts, defaultWavDir, queue, maxTtsWorkers, mix, image, video);
    }

    public IReadOnlyDictionary<PipelineStage, IPipelineStage> Stages => _stages;

    /// <summary>
    /// Test/direct mode: the stage implementations are supplied directly (the TtsStage uses
    /// BatchRenderer with a per-job completion signal instead of the shared queue).
    /// </summary>
    public PipelineRunner(IDbContextFactory<NovelDbContext> dbFactory, IEnumerable<IPipelineStage> stages)
    {
        _dbFactory = dbFactory;
        _defaultWavDir = "";
        _stages = stages.ToDictionary(s => s.Stage);
    }

    private static IReadOnlyDictionary<PipelineStage, IPipelineStage> BuildStageMap(
        IDbContextFactory<NovelDbContext> dbFactory,
        TtsGateway tts,
        string defaultWavDir,
        RenderQueue? queue,
        int maxTtsWorkers,
        IMixStage? mix,
        IImageStage? image,
        IVideoStage? video)
    {
        IPipelineStage ttsStage = queue is not null
            ? new QueueTtsStage(queue)
            : new BatchTtsStage(dbFactory, tts, defaultWavDir, null, maxTtsWorkers);

        IReadOnlyDictionary<PipelineStage, IPipelineStage> map = new Dictionary<PipelineStage, IPipelineStage>
        {
            [PipelineStage.Parse] = new NoOpParseStage(),
            [PipelineStage.Annotate] = new NoOpAnnotateStage(),
            [PipelineStage.Cast] = new NoOpCastStage(),
            [PipelineStage.Tts] = ttsStage,
            [PipelineStage.Mix] = mix ?? new NoOpMixStage(),
            [PipelineStage.Images] = image ?? new NoOpImageStage(),
            [PipelineStage.Video] = video ?? new NoOpVideoStage(),
        };
        return map;
    }

    /// <summary>
    /// Creates a persisted pipeline run (and its per-stage rows, all pending) for a project
    /// and returns the run id.
    /// </summary>
    public Task<int> CreateRunAsync(int projectId, CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(_dbFactory, async db =>
        {
            var run = new PipelineRunRow
            {
                ProjectId = projectId,
                Status = PipelineRunStatus.Pending,
                CreatedAtUtc = DateTime.UtcNow,
            };
            db.PipelineRuns.Add(run);
            await db.SaveChangesAsync(ct);

            foreach (var stage in DefaultStages)
            {
                db.PipelineStages.Add(new PipelineStageRow
                {
                    RunId = run.Id,
                    Stage = PipelineStageNames.ToName(stage),
                    Status = PipelineStageStatus.Pending,
                });
            }

            await db.SaveChangesAsync(ct);
            return run.Id;
        }, ct);

    /// <summary>
    /// Runs a persisted pipeline run to completion (or until failure/cancellation).
    /// Stages already marked done in the database are skipped, so calling this after a
    /// crash resumes from the first incomplete stage. Returns false when the run failed or
    /// was cancelled; true when every stage completed.
    /// </summary>
    public async Task<bool> RunAsync(int runId, PipelineRunOptions? options = null, CancellationToken ct = default)
    {
        options ??= new PipelineRunOptions();
        var order = options.Stages ?? DefaultStages;

        var run = await LoadRunAsync(runId, ct)
            ?? throw new InvalidOperationException($"Pipeline run {runId} not found.");

        // Resume: a run left "running" by a crash starts again; a completed run is a no-op.
        if (run.Status == PipelineRunStatus.Completed)
            return true;
        if (run.Status == PipelineRunStatus.Cancelled)
            run.Status = PipelineRunStatus.Running;

        await SetRunStatusAsync(runId, PipelineRunStatus.Running, null, ct);

        foreach (var stage in order)
        {
            ct.ThrowIfCancellationRequested();

            var stageRow = await LoadStageAsync(runId, PipelineStageNames.ToName(stage), ct)
                ?? throw new InvalidOperationException(
                    $"Pipeline run {runId} has no stage row '{stage}' (stage list mismatch).");

            // Resume: stages already done are skipped without touching their rows.
            if (stageRow.Status == PipelineStageStatus.Done)
                continue;

            var policy = options.RetryOverrides is not null && options.RetryOverrides.TryGetValue(stage, out var overridePolicy)
                ? overridePolicy
                : options.Retry ?? new PipelineRetryPolicy();

            var progress = options.Progress ?? new NoOpPipelineProgress();
            var result = await ExecuteStageWithRetryAsync(runId, run.ProjectId, stage, stageRow.Id, policy, progress, ct);
            if (result != PipelineStageOutcome.Success)
            {
                await SetRunStatusAsync(runId, ct.IsCancellationRequested
                    ? PipelineRunStatus.Cancelled
                    : PipelineRunStatus.Failed, PipelineStageNames.ToName(stage), ct);
                return false;
            }
        }

        await SetRunStatusAsync(runId, PipelineRunStatus.Completed, null, ct);
        return true;
    }

    private async Task<PipelineStageOutcome> ExecuteStageWithRetryAsync(
        int runId,
        int projectId,
        PipelineStage stage,
        int stageRowId,
        PipelineRetryPolicy policy,
        IPipelineProgress progress,
        CancellationToken ct)
    {
        var stageName = PipelineStageNames.ToName(stage);
        Exception? lastError = null;
        var totalAttempts = policy.Retries + 1;

        for (var attempt = 1; attempt <= totalAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var stageRow = await LoadStageAsyncByIdAsync(stageRowId, ct)
                ?? throw new InvalidOperationException($"Pipeline stage row {stageRowId} not found.");

            stageRow.Status = PipelineStageStatus.Running;
            stageRow.StartedAtUtc = DateTime.UtcNow;
            stageRow.Error = null;
            await SaveStageRowAsync(stageRow, ct);
            await SetRunStageAsync(runId, stageName, ct);
            SafeReport(() => progress.StageStarted(stage, attempt));

            if (!_stages.TryGetValue(stage, out var stageImpl))
            {
                lastError = new InvalidOperationException($"No implementation registered for stage '{stageName}'.");
            }
            else
            {
                try
                {
                    var outcome = await stageImpl.ExecuteAsync(
                        new PipelineStageContext(runId, projectId, stage, attempt), ct);
                    if (outcome == PipelineStageOutcome.Success)
                    {
                        stageRow.Status = PipelineStageStatus.Done;
                        stageRow.FinishedAtUtc = DateTime.UtcNow;
                        stageRow.Error = null;
                        await SaveStageRowAsync(stageRow, ct);
                        SafeReport(() => progress.StageCompleted(stage));
                        return PipelineStageOutcome.Success;
                    }

                    lastError = new InvalidOperationException($"Stage '{stageName}' reported failure.");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            // Failure recorded on the stage row; retry only when attempts remain.
            stageRow.Status = PipelineStageStatus.Failed;
            stageRow.FinishedAtUtc = DateTime.UtcNow;
            stageRow.Error = lastError?.Message;
            await SaveStageRowAsync(stageRow, ct);

            if (attempt < totalAttempts)
                await Task.Delay(policy.BackoffFor(attempt), ct);
        }

        SafeReport(() => progress.StageFailed(stage, lastError ?? new InvalidOperationException($"Stage '{stageName}' failed.")));
        return PipelineStageOutcome.Failed;
    }

    private async Task<PipelineRunRow?> LoadRunAsync(int runId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.PipelineRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct);
    }

    private async Task<PipelineStageRow?> LoadStageAsync(int runId, string stageName, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.PipelineStages.AsNoTracking()
            .FirstOrDefaultAsync(s => s.RunId == runId && s.Stage == stageName, ct);
    }

    private async Task<PipelineStageRow?> LoadStageAsyncByIdAsync(int stageRowId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.PipelineStages.FirstOrDefaultAsync(s => s.Id == stageRowId, ct);
    }

    private async Task SaveStageRowAsync(PipelineStageRow row, CancellationToken ct)
    {
        // Attach the (loaded, now-modified) row explicitly; the new context has no tracked
        // copy, and Attach+Modified persists every property.
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.PipelineStages.Attach(row);
        db.Entry(row).State = EntityState.Modified;
        await db.SaveChangesAsync(ct);
    }

    private static void SafeReport(Action report)
    {
        try
        {
            report();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Pipeline progress report failed: {ex.Message}");
        }
    }

    private async Task SetRunStatusAsync(int runId, string status, string? currentStage, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await db.PipelineRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, status)
                .SetProperty(r => r.CurrentStage, currentStage ?? ""), ct);
    }

    private async Task SetRunStageAsync(int runId, string stageName, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await db.PipelineRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CurrentStage, stageName), ct);
    }
}