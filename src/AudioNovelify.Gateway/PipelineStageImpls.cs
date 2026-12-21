using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Gateway;

/// <summary>
/// Placeholder Parse stage: the source-text splitting/sectioning that AnnotationStudio's
/// NovelSectionSplitter will own (M1 deterministic parser). No-op for now; wiring lands
/// with the annotation rework.
/// </summary>
public sealed class NoOpParseStage : IPipelineStage
{
    public PipelineStage Stage => PipelineStage.Parse;

    public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct) =>
        Task.FromResult(PipelineStageOutcome.Success);
}

/// <summary>
/// Placeholder Annotate stage: per-chapter annotation via LlmScriptAnnotator + the
/// ProjectStore chapter checkpoint APIs. No-op for now; wiring lands with the annotation
/// rework (the store APIs it needs already exist).
/// </summary>
public sealed class NoOpAnnotateStage : IPipelineStage
{
    public PipelineStage Stage => PipelineStage.Annotate;

    public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct) =>
        Task.FromResult(PipelineStageOutcome.Success);
}

/// <summary>
/// Placeholder Cast stage: character/voice resolution (UpsertCharacterAsync, auto-cast in
/// M3). No-op for now.
/// </summary>
public sealed class NoOpCastStage : IPipelineStage
{
    public PipelineStage Stage => PipelineStage.Cast;

    public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct) =>
        Task.FromResult(PipelineStageOutcome.Success);
}

/// <summary>
/// TTS stage backed by the shared RenderQueue: the stage enqueues the project's pending
/// work and returns immediately; the queue's consumer (RenderQueue pipeline in the host)
/// IS the worker pool. This is the "queue becomes the worker pool" path - the stage never
/// wraps a queue in a queue.
/// </summary>
public sealed class QueueTtsStage : IPipelineStage
{
    private readonly RenderQueue _queue;

    public QueueTtsStage(RenderQueue queue) => _queue = queue;

    public PipelineStage Stage => PipelineStage.Tts;

    public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct)
    {
        var job = new RenderJob(
            Array.Empty<int>(),
            new TtsOptions("local", "auto", "English", "", null),
            ProjectId: context.ProjectId);
        _queue.Enqueue(job);
        return Task.FromResult(PipelineStageOutcome.Success);
    }
}

/// <summary>
/// TTS stage backed by BatchRenderer in direct-execution mode: collects the project's
/// non-done chunk ids and renders them with the configured worker count. Used by the
/// test/direct-mode runner where no host queue consumer exists.
/// </summary>
public sealed class BatchTtsStage : IPipelineStage
{
    private readonly IDbContextFactory<NovelDbContext> _dbFactory;
    private readonly string _defaultWavDir;
    private readonly TtsOptions _ttsOptions;
    private readonly int _maxWorkers;

    public BatchTtsStage(
        IDbContextFactory<NovelDbContext> dbFactory,
        TtsGateway tts,
        string defaultWavDir,
        TtsOptions? ttsOptions = null,
        int maxWorkers = 4)
    {
        _dbFactory = dbFactory;
        _defaultWavDir = defaultWavDir;
        _ttsOptions = ttsOptions ?? new TtsOptions("local", "auto", "English", "", null);
        _maxWorkers = Math.Max(1, maxWorkers);
        _tts = tts;
    }

    private readonly TtsGateway _tts;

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

        var job = new RenderJob(chunkIds, _ttsOptions, ProjectId: context.ProjectId, WavDir: _defaultWavDir);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        job = job with { Completion = completion };

        var renderer = new BatchRenderer(_tts, _dbFactory, _defaultWavDir);
        await renderer.RenderPendingAsync(job, new NoOpRenderProgress(), _maxWorkers, ct);
        completion.TrySetResult(true);
        return PipelineStageOutcome.Success;
    }

    private sealed class NoOpRenderProgress : IRenderProgress
    {
        public void Report(int chunkId, string status, int done, int total) { }
    }
}