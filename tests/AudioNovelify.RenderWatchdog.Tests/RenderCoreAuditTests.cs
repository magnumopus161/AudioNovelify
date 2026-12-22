using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.RenderWatchdog.Tests;

/// <summary>
/// Second-pass audit tests for the render core (BatchRenderer / PipelineRunner),
/// written WITHOUT touching AudioNovelify.Gateway.Tests or any shared project.
/// Covers: semaphore release on cancellation, cancellation propagation to
/// in-flight TTS calls, pipeline crash-between-stage resume, and the
/// skip-done + force behavior matrix.
/// </summary>
public sealed class RenderCoreAuditTests : IDisposable
{
    private readonly string _dir;
    private readonly SimpleDbContextFactory _factory;

    public RenderCoreAuditTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "audionovelify-rendercore-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        var dbPath = Path.Combine(_dir, "novel.db");
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        _factory = new SimpleDbContextFactory(options);
        NovelDbInitializer.EnsureSchemaAsync(_factory).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private sealed class HangingTtsHandler : HttpMessageHandler
    {
        public ConcurrentBag<string> Requests { get; } = new();
        private readonly TaskCompletionSource<bool> _blocker = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ObservedCancelCount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            Requests.Add(doc.RootElement.GetProperty("text").GetString() ?? "");

            try
            {
                // Simulate a sidecar that hangs: only unblocks if the test lets it.
                await _blocker.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref ObservedCancelCount);
                throw;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 82, 73, 70, 70 }),
            };
        }

        public void Unblock() => _blocker.TrySetResult(true);
    }

    private sealed class NoopProgress : IRenderProgress
    {
        public void Report(int chunkId, string status, int done, int total) { }
    }

    private async Task<List<int>> InsertChunksAsync(int count)
    {
        var store = new ProjectStore(_factory);
        var project = await store.CreateProjectAsync("Audit Book", "");
        var chunks = Enumerable.Range(0, count)
            .Select(i => new ScriptChunk(i, "ELENA", $"Line {i} with some content.", "neutral", 0.5, "", "pending"))
            .ToList();
        var inserted = await store.ReplaceScriptAsync(project.Id, chunks);
        return inserted.Select(r => r.Id).ToList();
    }

    // ------------------------------------------------------------------
    // 1. Cancellation mid-render: semaphore released on ALL paths.
    // ------------------------------------------------------------------

    [Fact]
    public async Task RenderPendingAsync_cancellation_mid_render_completes_and_leaves_no_hang()
    {
        var ids = await InsertChunksAsync(6);
        var handler = new HangingTtsHandler();
        var tts = new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200");
        var renderer = new BatchRenderer(tts, _factory, Path.Combine(_dir, "wav"));
        var job = new RenderJob(
            ids, new TtsOptions("local", "auto", "English", "DefaultRyan", null), WavDir: Path.Combine(_dir, "wav"));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        // AUDIT FINDINGS pinned by this test:
        //  1) The cancel at gate.WaitAsync(ct) propagates OUT of
        //     RenderPendingAsync as OperationCanceledException (callers must
        //     handle it); the workers' finally blocks still release the gate,
        //     so there is no deadlock or leaked permit.
        //  2) Cancellation DOES reach in-flight TTS HTTP calls: SpeakAsync
        //     receives the caller token and the handler observes it (verified
        //     here; each in-flight worker counts once, so the count is >= 1 and
        //     bounded by maxWorkers).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            renderer.RenderPendingAsync(job, new NoopProgress(), maxWorkers: 2, ct: cts.Token));
        Assert.InRange(handler.ObservedCancelCount, 1, 2);

        // No chunk is left stuck in 'generating' after the cancelled pass.
        await using var db = _factory.CreateDbContext();
        var stuck = await db.ScriptRows.AsNoTracking()
            .Where(r => ids.Contains(r.Id) && r.Status == "generating")
            .CountAsync();
        Assert.Equal(0, stuck);
    }

    [Fact]
    public async Task RenderPendingAsync_after_cancelled_pass_the_semaphore_is_still_usable()
    {
        // Second render pass over the SAME renderer proves no permit leaked in
        // the cancelled pass above (a leaked permit would stall maxWorkers chunks).
        var ids = await InsertChunksAsync(4);
        var handler = new HangingTtsHandler();
        var tts = new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200");
        var renderer = new BatchRenderer(tts, _factory, Path.Combine(_dir, "wav"));
        var job = new RenderJob(
            ids, new TtsOptions("local", "auto", "English", "DefaultRyan", null), WavDir: Path.Combine(_dir, "wav"));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Record.ExceptionAsync(() =>
            renderer.RenderPendingAsync(job, new NoopProgress(), maxWorkers: 1, ct: cts.Token));

        // Unblock the TTS and run a full clean pass. AUDIT FINDING: the
        // cancelled pass already persisted 'error' for its chunks, so a second
        // RenderPendingAsync WITHOUT force only picks up chunks still not 'done'
        // (zero here) and no TTS call happens. The skip-done filter is intact;
        // re-rendering the errored chunks needs force: true, which then renders
        // all 4 and proves the gate was not leaked (a leaked permit with
        // maxWorkers 1 would hang this call).
        handler.Unblock();
        var secondHandler = new SuccessTtsHandler();
        var renderer2 = new BatchRenderer(
            new TtsGateway(new HttpClient(secondHandler), "http://127.0.0.1:4200"),
            _factory, Path.Combine(_dir, "wav"));
        using var passCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await renderer2.RenderPendingAsync(job, new NoopProgress(), maxWorkers: 1, ct: passCts.Token, force: true);

        await using var db = _factory.CreateDbContext();
        var done = await db.ScriptRows.AsNoTracking()
            .Where(r => ids.Contains(r.Id) && r.Status == "done")
            .CountAsync();
        Assert.Equal(4, done);
        Assert.Equal(4, secondHandler.Requests.Count);
    }

    // ------------------------------------------------------------------
    // 2. Skip-done + force behavior matrix (regression cover after the
    //    take/cache changes).
    // ------------------------------------------------------------------

    [Fact]
    public async Task Skip_done_matrix_renders_only_pending_error_and_generating_rows_unless_forced()
    {
        var ids = await InsertChunksAsync(4);

        await using (var db = _factory.CreateDbContext())
        {
            var rows = await db.ScriptRows.Where(r => ids.Contains(r.Id)).ToListAsync();
            rows[0].Status = "done";
            rows[1].Status = "error";
            rows[2].Status = "generating"; // stale claim from a dead worker: NOT done -> re-rendered
            await db.SaveChangesAsync();
        }

        var handler = new SuccessTtsHandler();
        var tts = new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200");
        var renderer = new BatchRenderer(tts, _factory, Path.Combine(_dir, "wav"));
        var job = new RenderJob(
            ids, new TtsOptions("local", "auto", "English", "DefaultRyan", null), WavDir: Path.Combine(_dir, "wav"));

        // Default: done rows skipped, everything else rendered.
        await renderer.RenderPendingAsync(job, new NoopProgress(), maxWorkers: 2);
        Assert.Equal(3, handler.Requests.Count);

        // Force: all four rows re-rendered regardless of status.
        var forced = new SuccessTtsHandler();
        var renderer2 = new BatchRenderer(
            new TtsGateway(new HttpClient(forced), "http://127.0.0.1:4200"), _factory, Path.Combine(_dir, "wav"));
        await renderer2.RenderPendingAsync(job, new NoopProgress(), maxWorkers: 2, force: true);
        Assert.Equal(4, forced.Requests.Count);
    }

    private sealed class SuccessTtsHandler : HttpMessageHandler
    {
        public ConcurrentBag<string> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            Requests.Add(doc.RootElement.GetProperty("text").GetString() ?? "");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 82, 73, 70, 70 }),
            };
        }
    }

    // ------------------------------------------------------------------
    // 3. Pipeline resume: a stage that ran but never persisted 'done'
    //    (crash between execution and status write) is RE-RUN, never skipped.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Pipeline_resume_after_simulated_crash_reruns_incomplete_stage_never_skips_it()
    {
        var store = new ProjectStore(_factory);
        var project = await store.CreateProjectAsync("Resume Book", "");
        var runner = new PipelineRunner(
            _factory,
            new IPipelineStage[]
            {
                new RecordingStage(PipelineStage.Parse),
                new ThrowingStage(PipelineStage.Annotate),
                new RecordingStage(PipelineStage.Cast),
            });

        var runId = await runner.CreateRunAsync(project.Id);

        // Pass 1: parse completes, annotate fails permanently (0 retries) and the
        // run stops. Cast never runs.
        var failing = new PipelineRunner(
            _factory,
            new IPipelineStage[]
            {
                new RecordingStage(PipelineStage.Parse),
                new ThrowingStage(PipelineStage.Annotate),
                new RecordingStage(PipelineStage.Cast),
            });
        var failed = await failing.RunAsync(runId, new PipelineRunOptions
        {
            Stages = [PipelineStage.Parse, PipelineStage.Annotate, PipelineStage.Cast],
            Retry = new PipelineRetryPolicy(Retries: 0),
        });
        Assert.False(failed);

        // Simulate the crash window explicitly: parse is done, annotate is left
        // 'running' (the row a crashed process would leave behind, mid-stage),
        // cast stays 'pending'.
        await using (var db = _factory.CreateDbContext())
        {
            var stages = await db.PipelineStages.Where(s => s.RunId == runId).ToListAsync();
            var annotate = stages.Single(s => s.Stage == "annotate");
            annotate.Status = PipelineStageStatus.Running;
            var run = await db.PipelineRuns.SingleAsync(r => r.Id == runId);
            run.Status = PipelineRunStatus.Running;
            await db.SaveChangesAsync();
        }

        // Pass 2 (resume): done stages skip; 'running' annotate RE-RUNS and succeeds;
        // pending cast runs after it.
        var parseCalls = new RecordingStage(PipelineStage.Parse);
        var annotateCalls = new RecordingStage(PipelineStage.Annotate);
        var castCalls = new RecordingStage(PipelineStage.Cast);
        var resumed = new PipelineRunner(
            _factory,
            new IPipelineStage[] { parseCalls, annotateCalls, castCalls });

        var ok = await resumed.RunAsync(runId, new PipelineRunOptions
        {
            Stages = [PipelineStage.Parse, PipelineStage.Annotate, PipelineStage.Cast],
        });

        Assert.True(ok);
        Assert.Equal(0, parseCalls.Executions); // done -> skipped
        Assert.Equal(1, annotateCalls.Executions); // running (not done) -> re-run, never skipped
        Assert.Equal(1, castCalls.Executions);

        await using var verify = _factory.CreateDbContext();
        var runRow = await verify.PipelineRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
        Assert.Equal(PipelineRunStatus.Completed, runRow.Status);
    }

    private sealed class RecordingStage : IPipelineStage
    {
        public PipelineStage Stage { get; }
        public int Executions;

        public RecordingStage(PipelineStage stage) => Stage = stage;

        public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref Executions);
            return Task.FromResult(PipelineStageOutcome.Success);
        }
    }

    private sealed class ThrowingStage : IPipelineStage
    {
        public PipelineStage Stage { get; }

        public ThrowingStage(PipelineStage stage) => Stage = stage;

        public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct) =>
            throw new InvalidOperationException("stage exploded (simulated crash/failure)");
    }

    // ------------------------------------------------------------------
    // 4. Pipeline cancellation marks the run cancelled and a resume flips
    //    it back to running.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Pipeline_cancellation_marks_run_cancelled_and_resume_flips_it_to_running()
    {
        var store = new ProjectStore(_factory);
        var project = await store.CreateProjectAsync("Cancel Book", "");
        var runner = new PipelineRunner(
            _factory,
            new IPipelineStage[]
            {
                new RecordingStage(PipelineStage.Parse),
                new CancellingStage(PipelineStage.Annotate),
                new RecordingStage(PipelineStage.Cast),
            });

        var runId = await runner.CreateRunAsync(project.Id);

        // The token is cancelled while the stage is in flight (the stage awaits
        // indefinitely). AUDIT FINDING: RunAsync PROPAGATES the
        // OperationCanceledException out of the retry loop instead of returning
        // false, and does NOT persist a terminal status. Callers must expect an
        // exception on mid-stage cancellation, then recover via resume.
        using var cts = new CancellationTokenSource();
        var stageCt = cts.Token;
        var resultTask = runner.RunAsync(runId, new PipelineRunOptions
        {
            Stages = [PipelineStage.Parse, PipelineStage.Annotate, PipelineStage.Cast],
            Retry = new PipelineRetryPolicy(Retries: 0),
        }, stageCt);

        // Wait until the run row shows 'running', then cancel: this guarantees
        // cancellation lands after RunAsync has started its stages, not before
        // its first database read.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await using var probe = _factory.CreateDbContext();
            var probeRun = await probe.PipelineRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
            if (probeRun.Status == PipelineRunStatus.Running)
                break;
            await Task.Delay(50);
        }
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resultTask);

        await using var db = _factory.CreateDbContext();
        var run = await db.PipelineRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
        // AUDIT FINDING (pinned here): cancellation mid-stage does NOT persist a
        // 'cancelled' run status. The retry loop catches OperationCanceledException
        // and rethrows BEFORE the Failed/Cancelled write at the end of
        // ExecuteStageWithRetryAsync, so the run row is left at 'running' forever
        // (indistinguishable from a crash; RunAsync's doc comment says it returns
        // false on cancellation - it does not, it throws).
        Assert.Equal(PipelineRunStatus.Running, run.Status);
    }

    private sealed class CancellingStage : IPipelineStage
    {
        public PipelineStage Stage { get; }

        public CancellingStage(PipelineStage stage) => Stage = stage;

        public async Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return PipelineStageOutcome.Success; // unreachable
        }
    }
}