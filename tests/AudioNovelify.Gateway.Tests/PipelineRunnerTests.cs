using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class PipelineRunnerTests
{
    private static (string Dir, SimpleDbContextFactory Factory) CreateTempDbFactory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-pipeline-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "novel.db");
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        return (dir, new SimpleDbContextFactory(options));
    }

    private static void CleanupDir(string dir)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, true);
    }

    private static async Task<(int ProjectId, SimpleDbContextFactory Factory, string Dir)> CreateProjectAsync()
    {
        var (dir, factory) = CreateTempDbFactory();
        await NovelDbInitializer.EnsureSchemaAsync(factory);
        var store = new ProjectStore(factory);
        var project = await store.CreateProjectAsync("Pipeline Book", "");
        return (project.Id, factory, dir);
    }

    /// <summary>Records every stage execution in order; can be told to fail specific attempts.</summary>
    private sealed class RecordingStage : IPipelineStage
    {
        private readonly Func<int, PipelineStageOutcome>? _failIf; // attempt-based failure
        public PipelineStage Stage { get; }
        public ConcurrentBag<string> Calls { get; } = new();
        public int Executions;

        public RecordingStage(PipelineStage stage, Func<int, PipelineStageOutcome>? failIf = null)
        {
            Stage = stage;
            _failIf = failIf;
        }

        public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref Executions);
            Calls.Add($"{context.Stage}/{context.Attempt}");
            var outcome = _failIf?.Invoke(context.Attempt) ?? PipelineStageOutcome.Success;
            return Task.FromResult(outcome);
        }
    }

    private sealed class SpyProgress : IPipelineProgress
    {
        public ConcurrentBag<string> Events { get; } = new();

        public void StageStarted(PipelineStage stage, int attempt) => Events.Add($"started:{stage}:{attempt}");
        public void StageCompleted(PipelineStage stage) => Events.Add($"completed:{stage}");
        public void StageFailed(PipelineStage stage, Exception error) => Events.Add($"failed:{stage}");
    }

    private static async Task<List<(string Stage, string Status)>> ReadStagesAsync(
        SimpleDbContextFactory factory, int runId)
    {
        await using var db = factory.CreateDbContext();
        return await db.PipelineStages.AsNoTracking()
            .Where(s => s.RunId == runId)
            .OrderBy(s => s.Id)
            .Select(s => new ValueTuple<string, string>(s.Stage, s.Status))
            .ToListAsync();
    }

    private static async Task<(string Status, string CurrentStage)> ReadRunAsync(
        SimpleDbContextFactory factory, int runId)
    {
        await using var db = factory.CreateDbContext();
        var run = await db.PipelineRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
        return (run.Status, run.CurrentStage);
    }

    [Fact]
    public async Task RunAsync_executes_stages_in_order_and_marks_run_completed()
    {
        var (projectId, factory, dir) = await CreateProjectAsync();
        try
        {
            var runner = new PipelineRunner(factory, new IPipelineStage[]
            {
                new RecordingStage(PipelineStage.Parse),
                new RecordingStage(PipelineStage.Annotate),
                new RecordingStage(PipelineStage.Cast),
                new RecordingStage(PipelineStage.Tts),
                new RecordingStage(PipelineStage.Mix),
                new RecordingStage(PipelineStage.Images),
                new RecordingStage(PipelineStage.Video),
            });

            var runId = await runner.CreateRunAsync(projectId);
            var ok = await runner.RunAsync(runId);

            Assert.True(ok);
            var (status, _) = await ReadRunAsync(factory, runId);
            Assert.Equal(PipelineRunStatus.Completed, status);

            var stages = await ReadStagesAsync(factory, runId);
            Assert.Equal(7, stages.Count);
            Assert.All(stages, s => Assert.Equal(PipelineStageStatus.Done, s.Status));
            Assert.Equal(
                ["parse", "annotate", "cast", "tts", "mix", "images", "video"],
                stages.Select(s => s.Stage).ToArray());
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task RunAsync_resumes_from_first_incomplete_stage_skipping_done_ones()
    {
        var (projectId, factory, dir) = await CreateProjectAsync();
        try
        {
            var parse = new RecordingStage(PipelineStage.Parse);
            var annotate = new RecordingStage(PipelineStage.Annotate);
            var cast = new RecordingStage(PipelineStage.Cast);
            var runner = new PipelineRunner(factory, new IPipelineStage[] { parse, annotate, cast });

            var runId = await runner.CreateRunAsync(projectId);

            // Simulate a crash: run parse, then mark it done but leave the run "running".
            var okFirst = await runner.RunAsync(runId, new PipelineRunOptions
            {
                Stages = [PipelineStage.Parse],
            });
            Assert.True(okFirst);

            // Manually reset run status to running (as a crash would leave it) and re-run
            // the full default order restricted to our three stages: parse must be skipped.
            await using (var db = factory.CreateDbContext())
            {
                await db.PipelineRuns.Where(r => r.Id == runId)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, PipelineRunStatus.Running));
            }

            var okSecond = await runner.RunAsync(runId, new PipelineRunOptions
            {
                Stages = [PipelineStage.Parse, PipelineStage.Annotate, PipelineStage.Cast],
            });
            Assert.True(okSecond);

            Assert.Equal(1, parse.Executions);  // skipped on resume
            Assert.Equal(1, annotate.Executions);
            Assert.Equal(1, cast.Executions);

            var (status, current) = await ReadRunAsync(factory, runId);
            Assert.Equal(PipelineRunStatus.Completed, status);
            // Completion clears CurrentStage: there is no "currently running" stage left.
            Assert.Equal("", current);

            var stages = await ReadStagesAsync(factory, runId);
            // Only the stages in the restricted order ran; the rest stay pending.
            Assert.Equal(PipelineStageStatus.Done, stages.Single(s => s.Stage == "parse").Status);
            Assert.Equal(PipelineStageStatus.Done, stages.Single(s => s.Stage == "annotate").Status);
            Assert.Equal(PipelineStageStatus.Done, stages.Single(s => s.Stage == "cast").Status);
            Assert.Equal(PipelineStageStatus.Pending, stages.Single(s => s.Stage == "tts").Status);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task RunAsync_retries_failing_stage_then_succeeds()
    {
        var (projectId, factory, dir) = await CreateProjectAsync();
        try
        {
            var flaky = new RecordingStage(PipelineStage.Tts, attempt => attempt < 3
                ? PipelineStageOutcome.Failed
                : PipelineStageOutcome.Success);
            var runner = new PipelineRunner(factory, new IPipelineStage[] { flaky });

            var runId = await runner.CreateRunAsync(projectId);
            var ok = await runner.RunAsync(runId, new PipelineRunOptions
            {
                Stages = [PipelineStage.Tts],
                Retry = new PipelineRetryPolicy(Retries: 3, RetryDelay: TimeSpan.FromMilliseconds(1)),
            });

            Assert.True(ok);
            Assert.Equal(3, flaky.Executions);

            var stages = await ReadStagesAsync(factory, runId);
            var tts = stages.Single(s => s.Stage == "tts");
            Assert.Equal(PipelineStageStatus.Done, tts.Status);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task RunAsync_marks_run_failed_after_exhausted_retries()
    {
        var (projectId, factory, dir) = await CreateProjectAsync();
        try
        {
            var failing = new RecordingStage(PipelineStage.Annotate, _ => PipelineStageOutcome.Failed);
            var later = new RecordingStage(PipelineStage.Cast);
            var runner = new PipelineRunner(factory, new IPipelineStage[] { failing, later });

            var runId = await runner.CreateRunAsync(projectId);
            var progress = new SpyProgress();
            var ok = await runner.RunAsync(runId, new PipelineRunOptions
            {
                Stages = [PipelineStage.Annotate, PipelineStage.Cast],
                Retry = new PipelineRetryPolicy(Retries: 2, RetryDelay: TimeSpan.FromMilliseconds(1)),
                Progress = progress,
            });

            Assert.False(ok);
            Assert.Equal(3, failing.Executions); // 1 + 2 retries
            Assert.Equal(0, later.Executions);   // later stage never ran

            var (status, current) = await ReadRunAsync(factory, runId);
            Assert.Equal(PipelineRunStatus.Failed, status);
            Assert.Equal("annotate", current);

            var stages = await ReadStagesAsync(factory, runId);
            Assert.Equal(PipelineStageStatus.Failed, stages.Single(s => s.Stage == "annotate").Status);
            Assert.Contains(progress.Events, e => e == "failed:Annotate");
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task RunAsync_records_exception_message_on_stage_error()
    {
        var (projectId, factory, dir) = await CreateProjectAsync();
        try
        {
            IPipelineStage thrower = new ThrowingStage(PipelineStage.Mix, "mix exploded");
            var runner = new PipelineRunner(factory, new IPipelineStage[] { thrower });

            var runId = await runner.CreateRunAsync(projectId);
            var ok = await runner.RunAsync(runId, new PipelineRunOptions
            {
                Stages = [PipelineStage.Mix],
                Retry = new PipelineRetryPolicy(Retries: 0),
            });

            Assert.False(ok);
            await using var db = factory.CreateDbContext();
            var stage = await db.PipelineStages.AsNoTracking()
                .Where(s => s.Stage == "mix")
                .SingleAsync();
            Assert.Equal("mix exploded", stage.Error);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task RunAsync_honours_cancellation_before_starting_next_stage()
    {
        var (projectId, factory, dir) = await CreateProjectAsync();
        try
        {
            // Stage 1 cancels the token from inside its execution: the runner's loop must
            // notice at the next stage boundary and never start stage 2.
            using var cts = new CancellationTokenSource();
            var first = new CancellingStage(PipelineStage.Parse, cts);
            var second = new RecordingStage(PipelineStage.Annotate);
            var runner = new PipelineRunner(factory, new IPipelineStage[] { first, second });

            var runId = await runner.CreateRunAsync(projectId);
            var task = runner.RunAsync(runId, new PipelineRunOptions
            {
                Stages = [PipelineStage.Parse, PipelineStage.Annotate],
            }, cts.Token);

            var completed = await Task.WhenAny(task, Task.Delay(15000));
            Assert.Same(task, completed); // finished promptly, not hung

            // The run did not complete: either it returned false (cancel path) or threw.
            try
            {
                var ok = await task;
                Assert.False(ok);
            }
            catch (OperationCanceledException)
            {
                // Also acceptable: cancellation surfaced as an OperationCanceledException.
            }

            Assert.Equal(0, second.Executions); // stage 2 never ran
            var (status, _) = await ReadRunAsync(factory, runId);
            Assert.NotEqual(PipelineRunStatus.Completed, status);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    private sealed class CancellingStage : IPipelineStage
    {
        private readonly CancellationTokenSource _cts;
        public PipelineStage Stage { get; }

        public CancellingStage(PipelineStage stage, CancellationTokenSource cts)
        {
            Stage = stage;
            _cts = cts;
        }

        public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct)
        {
            _cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(PipelineStageOutcome.Success);
        }
    }

    [Fact]
    public async Task RunAsync_completed_run_is_no_op()
    {
        var (projectId, factory, dir) = await CreateProjectAsync();
        try
        {
            var stage = new RecordingStage(PipelineStage.Parse);
            var runner = new PipelineRunner(factory, new IPipelineStage[] { stage });

            var runId = await runner.CreateRunAsync(projectId);
            Assert.True(await runner.RunAsync(runId, new PipelineRunOptions { Stages = [PipelineStage.Parse] }));
            Assert.True(await runner.RunAsync(runId, new PipelineRunOptions { Stages = [PipelineStage.Parse] }));

            Assert.Equal(1, stage.Executions);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task QueueTtsStage_enqueues_job_with_project_id()
    {
        var queue = new RenderQueue();
        var stage = new QueueTtsStage(queue);

        var outcome = await stage.ExecuteAsync(new PipelineStageContext(1, 42, PipelineStage.Tts, 1), default);
        Assert.Equal(PipelineStageOutcome.Success, outcome);

        // The enqueued job carries the project id so the queue's consumer (worker pool)
        // can resolve chunk ids and voice profiles itself.
        using var cts = new CancellationTokenSource(2000);
        await foreach (var job in queue.ReadAllAsync(cts.Token))
        {
            Assert.Equal(42, job.ProjectId);
            break;
        }
    }

    private sealed class ThrowingStage : IPipelineStage
    {
        private readonly string _message;
        public PipelineStage Stage { get; }

        public ThrowingStage(PipelineStage stage, string message)
        {
            Stage = stage;
            _message = message;
        }

        public Task<PipelineStageOutcome> ExecuteAsync(PipelineStageContext context, CancellationToken ct) =>
            throw new InvalidOperationException(_message);
    }
}