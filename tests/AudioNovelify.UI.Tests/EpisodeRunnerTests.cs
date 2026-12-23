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
/// Covers the one-click episode (ROADMAP M2): EpisodeRunner stage sequencing with
/// fake stage work, resume-from-failed-stage checkpointing, per-stage progress
/// events, cancellation, and the EpisodeCostPreflight cap gate (block on Deny,
/// warn-and-proceed on Warn, no-cap Allow).
/// </summary>
public sealed class EpisodeRunnerTests : IDisposable
{
    private readonly string _dir;
    private readonly string _projectsDir;
    private readonly string _dataDir;
    private readonly string _configPath;

    public EpisodeRunnerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "audionovelify-episode-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _projectsDir = Path.Combine(_dir, "projects");
        _dataDir = Path.Combine(_dir, "data");
        _configPath = Path.Combine(_dir, "config.json");
        Directory.CreateDirectory(_projectsDir);
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private (SimpleDbContextFactory Factory, int ProjectId) CreateDbWithProject(params (string Speaker, string Text, string Status)[] rows)
    {
        var dbPath = Path.Combine(_dir, "novel-" + Guid.NewGuid().ToString("N") + ".db");
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        var factory = new SimpleDbContextFactory(options);
        NovelDbInitializer.EnsureSchemaAsync(factory).GetAwaiter().GetResult();

        using var db = factory.CreateDbContext();
        var project = new ProjectRow { Name = "Episode Book", Description = "", SourceText = "Once upon a time." };
        db.Projects.Add(project);
        db.SaveChanges();

        foreach (var (speaker, text, status) in rows)
        {
            db.ScriptRows.Add(new ScriptRow
            {
                ProjectId = project.Id,
                Speaker = speaker,
                Text = text,
                Emotion = "neutral",
                Status = status,
            });
        }
        db.SaveChanges();
        return (factory, project.Id);
    }

    private EpisodeRunner CreateRunner(
        SimpleDbContextFactory factory,
        string projectName = "Episode Book",
        Action<EpisodeStageEvent>? onEvent = null,
        IEpisodeCostLedger? ledger = null,
        double monthlyCapUsd = 0,
        Func<EpisodeCostEstimateInputs>? costInputs = null)
    {
        var config = new ConfigurationStore(_configPath);
        var projects = new ProjectStore(factory);
        var runner = new EpisodeRunner(
            factory, projects, config, _projectsDir, projectName,
            exportsDir: StoragePaths.ProjectExportsDir(_projectsDir, 0),
            wavDir: StoragePaths.ProjectWavDir(_projectsDir, 0),
            dataDir: _dataDir,
            llm: new FakeLlm(),
            costInputsResolver: costInputs,
            ledger: ledger,
            monthlyCapUsd: monthlyCapUsd);
        if (onEvent is not null)
            runner.StageEvent += onEvent;
        return runner;
    }

    private static EpisodeStagePlan Plan(
        bool annotate = false,
        bool tts = false,
        bool mix = false,
        bool images = false,
        bool video = false) => new(annotate, tts, mix, images, video);

    private static async Task<int> LatestRunIdAsync(SimpleDbContextFactory factory)
    {
        await using var db = factory.CreateDbContext();
        return await db.PipelineRuns.AsNoTracking().OrderByDescending(r => r.Id).Select(r => r.Id).FirstAsync();
    }

    // ---------- Stage sequencing ----------

    [Fact]
    public async Task RunAsync_SequencesAllStages_InOrder()
    {
        var (factory, projectId) = CreateDbWithProject(("A", "hello", "pending"));
        var events = new List<EpisodeStageEvent>();
        var lockObj = new object();

        // Annotate + tts on; mix off (no wavs exist in the test fixture), images off
        // (no provider resolver), video off (no ffmpeg).
        var runner = CreateRunner(factory, onEvent: e => { lock (lockObj) events.Add(e); });
        var ttsRendered = new List<(int ProjectId, IReadOnlyList<int> ChunkIds)>();

        var outcome = await runner.RunAsync(projectId, new EpisodeRunOptions(
            Plan(annotate: true, tts: true),
            TtsRender: (pid, ids, ct) =>
            {
                ttsRendered.Add((pid, ids));
                return Task.CompletedTask;
            }));

        Assert.Equal(EpisodeRunOutcome.Completed, outcome);
        Assert.Single(ttsRendered);
        Assert.Equal(projectId, ttsRendered[0].ProjectId);

        // Annotate ran (the fake LLM produced chunks and ReplaceScriptAsync saved
        // them), then tts; completions came in pipeline order.
        lock (lockObj)
        {
            var completed = events
                .Where(e => e.Status == EpisodeStageStatus.Completed)
                .Select(e => e.Stage)
                .ToList();
            Assert.Contains(PipelineStage.Annotate, completed);
            Assert.Contains(PipelineStage.Tts, completed);
            Assert.True(completed.IndexOf(PipelineStage.Annotate) < completed.IndexOf(PipelineStage.Tts));
        }

        // The annotation persisted script rows (source text replaced, cue sidecar).
        var rows = await new ProjectStore(factory).GetScriptRowsAsync(projectId);
        Assert.NotEmpty(rows);
        Assert.True(File.Exists(Path.Combine(
            AudioNovelify.UI.StoragePaths.ProjectRootDir(_projectsDir, projectId), "scene_cues.json")));
    }

    [Fact]
    public async Task RunAsync_TtsStage_ReceivesPendingChunkIds_Only()
    {
        var (factory, projectId) = CreateDbWithProject(
            ("A", "one", "done"),
            ("B", "two", "pending"),
            ("C", "three", "error"));

        var runner = CreateRunner(factory);
        List<int>? captured = null;
        var outcome = await runner.RunAsync(projectId, new EpisodeRunOptions(
            Plan(tts: true),
            TtsRender: (pid, ids, ct) => { captured = ids.ToList(); return Task.CompletedTask; }));

        Assert.Equal(EpisodeRunOutcome.Completed, outcome);
        Assert.NotNull(captured);
        Assert.Equal(2, captured!.Count); // the done row is excluded
        Assert.DoesNotContain(1, captured);
    }

    [Fact]
    public async Task RunAsync_ToggledOffStages_AreNoOps()
    {
        var (factory, projectId) = CreateDbWithProject(("A", "hello", "pending"));
        var events = new List<EpisodeStageEvent>();
        var lockObj = new object();

        var runner = CreateRunner(factory, onEvent: e => { lock (lockObj) events.Add(e); });
        var outcome = await runner.RunAsync(projectId, new EpisodeRunOptions(Plan(tts: true)));

        Assert.Equal(EpisodeRunOutcome.Completed, outcome);
        lock (lockObj)
        {
            Assert.DoesNotContain(events, e => e.Stage == PipelineStage.Mix && e.Status == EpisodeStageStatus.Running);
            Assert.DoesNotContain(events, e => e.Stage == PipelineStage.Images && e.Status == EpisodeStageStatus.Running);
            Assert.DoesNotContain(events, e => e.Stage == PipelineStage.Video && e.Status == EpisodeStageStatus.Running);
        }
    }

    // ---------- Resume from failed stage ----------

    [Fact]
    public async Task RunAsync_FailedStage_ResumesFromIt_NextRunSkipsDoneStages()
    {
        var (factory, projectId) = CreateDbWithProject(("A", "hello", "pending"));
        var runner = CreateRunner(factory);
        var wavDir = StoragePaths.ProjectWavDir(_projectsDir, projectId);
        Directory.CreateDirectory(wavDir);

        // First run: TTS fails.
        var attempts = 0;
        var first = await runner.RunAsync(projectId, new EpisodeRunOptions(
            Plan(tts: true, mix: true),
            TtsRender: (pid, ids, ct) =>
            {
                attempts++;
                throw new InvalidOperationException("render exploded");
            }));
        Assert.Equal(EpisodeRunOutcome.Failed, first);
        Assert.Equal(1, attempts);

        // Resume the SAME run: the TTS stage re-runs (writing its wavs this time)
        // and mix succeeds.
        var resumed = new List<EpisodeStageEvent>();
        var resumeRunner = CreateRunner(factory, onEvent: e => resumed.Add(e));
        var runId = await LatestRunIdAsync(factory);
        var second = await resumeRunner.ResumeAsync(projectId, runId, new EpisodeRunOptions(
            Plan(tts: true, mix: true),
            TtsRender: (pid, ids, ct) =>
            {
                foreach (var id in ids)
                    AudioNovelify.SoundStage.ToneGenerator.WriteSilence(
                        Path.Combine(wavDir, $"chunk_{id:D4}.wav"), 100);
                return Task.CompletedTask;
            }));
        Assert.Equal(EpisodeRunOutcome.Completed, second);
        Assert.Contains(resumed, e => e.Stage == PipelineStage.Mix && e.Status == EpisodeStageStatus.Completed);
    }

    [Fact]
    public async Task ResumeAsync_DoneStages_AreNotReExecuted()
    {
        var (factory, projectId) = CreateDbWithProject(("A", "hello", "pending"));
        var runner = CreateRunner(factory);
        var wavDir = StoragePaths.ProjectWavDir(_projectsDir, projectId);
        Directory.CreateDirectory(wavDir);
        var ttsCalls = 0;

        // First run completes tts + mix (the fake render writes its wavs).
        var first = await runner.RunAsync(projectId, new EpisodeRunOptions(
            Plan(tts: true, mix: true),
            TtsRender: (pid, ids, ct) =>
            {
                ttsCalls++;
                foreach (var id in ids)
                    AudioNovelify.SoundStage.ToneGenerator.WriteSilence(
                        Path.Combine(wavDir, $"chunk_{id:D4}.wav"), 100);
                return Task.CompletedTask;
            }));
        Assert.Equal(EpisodeRunOutcome.Completed, first);
        Assert.Equal(1, ttsCalls);

        // Resuming the completed run is a no-op: the pipeline runner returns true
        // immediately for a completed run, so TTS never runs again.
        var runId = await LatestRunIdAsync(factory);
        var second = await runner.ResumeAsync(projectId, runId, new EpisodeRunOptions(
            Plan(tts: true, mix: true),
            TtsRender: (pid, ids, ct) => { ttsCalls++; return Task.CompletedTask; }));
        Assert.Equal(EpisodeRunOutcome.Completed, second);
        Assert.Equal(1, ttsCalls);
    }

    [Fact]
    public async Task RunAsync_Failure_RecordsStageError_AndRunStatusFailed()
    {
        var (factory, projectId) = CreateDbWithProject(("A", "hello", "pending"));
        var runner = CreateRunner(factory);

        var outcome = await runner.RunAsync(projectId, new EpisodeRunOptions(
            Plan(tts: true),
            TtsRender: (pid, ids, ct) => throw new InvalidOperationException("boom")));

        Assert.Equal(EpisodeRunOutcome.Failed, outcome);

        await using var db = factory.CreateDbContext();
        var run = await db.PipelineRuns.AsNoTracking().OrderByDescending(r => r.Id).FirstAsync();
        Assert.Equal(PipelineRunStatus.Failed, run.Status);
        var failedStage = await db.PipelineStages.AsNoTracking()
            .SingleAsync(s => s.RunId == run.Id && s.Stage == "tts");
        Assert.Equal(PipelineStageStatus.Failed, failedStage.Status);
        Assert.Contains("boom", failedStage.Error ?? "");
    }

    // ---------- Progress events ----------

    [Fact]
    public async Task RunAsync_RaisesStartedAndCompleted_PerStage()
    {
        var (factory, projectId) = CreateDbWithProject(("A", "hello", "pending"));
        var events = new List<EpisodeStageEvent>();
        var lockObj = new object();
        var runner = CreateRunner(factory, onEvent: e => { lock (lockObj) events.Add(e); });

        await runner.RunAsync(projectId, new EpisodeRunOptions(
            Plan(tts: true),
            TtsRender: (pid, ids, ct) => Task.CompletedTask));

        lock (lockObj)
        {
            Assert.Contains(events, e => e.Stage == PipelineStage.Tts && e.Status == EpisodeStageStatus.Running);
            Assert.Contains(events, e => e.Stage == PipelineStage.Tts && e.Status == EpisodeStageStatus.Completed);
        }
    }

    // ---------- Cancellation ----------

    [Fact]
    public async Task RunAsync_Cancellation_ReturnsCancelled()
    {
        var (factory, projectId) = CreateDbWithProject(("A", "hello", "pending"));
        var runner = CreateRunner(factory);
        using var cts = new CancellationTokenSource();

        var task = runner.RunAsync(projectId, new EpisodeRunOptions(
            Plan(tts: true),
            TtsRender: async (pid, ids, ct) =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(30), cts.Token); }
                catch (OperationCanceledException) { throw; }
                ct.ThrowIfCancellationRequested();
            }),
            cts.Token);

        cts.Cancel();
        var outcome = await task;
        Assert.Equal(EpisodeRunOutcome.Cancelled, outcome);
    }

    // ---------- Cost cap gate inside the runner ----------

    [Fact]
    public async Task RunAsync_CapDeny_ThrowsBeforeAnyStageRuns()
    {
        var (factory, projectId) = CreateDbWithProject(("A", "hello", "pending"));
        var ledger = new FakeLedger(CapDecision.Deny);
        var runner = CreateRunner(factory, ledger: ledger, monthlyCapUsd: 1.0,
            costInputs: () => new EpisodeCostEstimateInputs { TtsCharacters = 100_000 });

        await Assert.ThrowsAsync<EpisodeCostCapException>(() => runner.RunAsync(projectId, new EpisodeRunOptions(
            EpisodeStagePlan.All,
            TtsRender: (pid, ids, ct) => throw new ShouldNeverRunException())));

        Assert.Equal(1, ledger.CheckCount);
    }

    [Fact]
    public async Task RunAsync_CapWarn_ProceedsWithTracedWarning()
    {
        var (factory, projectId) = CreateDbWithProject(("A", "hello", "pending"));
        var ledger = new FakeLedger(CapDecision.Warn);
        var runner = CreateRunner(factory, ledger: ledger, monthlyCapUsd: 1.0,
            costInputs: () => new EpisodeCostEstimateInputs { TtsCharacters = 100 });

        var outcome = await runner.RunAsync(projectId, new EpisodeRunOptions(
            Plan(tts: true),
            TtsRender: (pid, ids, ct) => Task.CompletedTask));

        Assert.Equal(EpisodeRunOutcome.Completed, outcome);
        Assert.Equal(1, ledger.CheckCount);
    }

    [Fact]
    public async Task RunAsync_QueuedTtsJob_RendersIntoProjectWavDir_AndSurfacesCancel()
    {
        var (factory, projectId) = CreateDbWithProject(("A", "hello", "pending"));
        var queue = new RenderQueue();
        var runner = new EpisodeRunner(
            factory, new ProjectStore(factory), new ConfigurationStore(_configPath), _projectsDir, "Episode Book",
            exportsDir: StoragePaths.ProjectExportsDir(_projectsDir, projectId),
            wavDir: StoragePaths.ProjectWavDir(_projectsDir, projectId),
            dataDir: _dataDir,
            llm: new FakeLlm(),
            queue: queue);

        var run = runner.RunAsync(projectId, new EpisodeRunOptions(Plan(tts: true)));

        await foreach (var job in queue.ReadAllAsync())
        {
            Assert.Equal(StoragePaths.ProjectWavDir(_projectsDir, projectId), job.WavDir);
            job.Completion!.SetCanceled();
            break;
        }

        // A job cancelled from the Editor must not look like a finished TTS stage.
        Assert.Equal(EpisodeRunOutcome.Failed, await run);
    }

    [Fact]
    public async Task EditorTakeService_records_takes_for_project_folder_renders()
    {
        var (factory, projectId) = CreateDbWithProject(("A", "hello", "done"));
        int chunkId;
        await using (var db = factory.CreateDbContext())
            chunkId = (await db.ScriptRows.SingleAsync()).Id;

        var wavDir = StoragePaths.ProjectWavDir(_projectsDir, projectId);
        Directory.CreateDirectory(wavDir);
        File.WriteAllBytes(Path.Combine(wavDir, $"chunk_{chunkId:D4}.wav"), [1]);

        await using var takes = new EditorTakeService(
            factory, new UiProgress(), [_projectsDir],
            () => new TtsOptions("local", "cloud", "English", "coral", null));

        Assert.NotNull(await takes.SaveTakeForChunkAsync(chunkId));
    }

    // ---------- EpisodeCostPreflight ----------

    [Fact]
    public void Estimate_PricesTtsImagesAndLlmSections()
    {
        var inputs = new EpisodeCostEstimateInputs
        {
            TtsCharacters = 10_000,
            LlmSections = 2,
            ImageCount = 3,
            TtsLedgerProvider = "openai",
            TtsModel = "tts-1",               // 0.015 / 1k chars -> 0.15
            ImageLedgerProvider = "google",
            ImageModel = GoogleImageProvider.DefaultModel, // 0.04 / image -> 0.12
        };

        var estimate = EpisodeCostPreflight.Estimate(inputs);

        Assert.Equal(10_000, estimate.TtsCharacters);
        Assert.Equal(3, estimate.ImageCount);
        Assert.Equal(0.15 + 0.12, estimate.EstimatedCostUsd, 6);
    }

    [Fact]
    public void Estimate_UnpricedProvider_EstimatesZero()
    {
        var inputs = new EpisodeCostEstimateInputs
        {
            TtsCharacters = 50_000,
            TtsLedgerProvider = "openai",
            TtsModel = "some-unpriced-model",
        };

        var estimate = EpisodeCostPreflight.Estimate(inputs);

        Assert.Equal(0, estimate.EstimatedCostUsd);
    }

    [Fact]
    public async Task Preflight_Deny_BlocksTheRun()
    {
        var ledger = new FakeLedger(CapDecision.Deny);
        var preflight = new EpisodeCostPreflight(ledger);
        var estimate = new EpisodeCostEstimate(1000, 0, 0, 999);

        var result = await preflight.CheckAsync(estimate, 5.0);

        Assert.Equal(EpisodePreflightVerdict.Deny, result.Verdict);
        Assert.False(result.CanStart);
    }

    [Fact]
    public async Task Preflight_Warn_AllowsWithVerdict()
    {
        var ledger = new FakeLedger(CapDecision.Warn);
        var preflight = new EpisodeCostPreflight(ledger);
        var estimate = new EpisodeCostEstimate(1000, 0, 0, 4);

        var result = await preflight.CheckAsync(estimate, 5.0);

        Assert.Equal(EpisodePreflightVerdict.Warn, result.Verdict);
        Assert.True(result.CanStart);
    }

    [Fact]
    public async Task Preflight_NonPositiveCap_DisablesTheGate()
    {
        var ledger = new FakeLedger(CapDecision.Deny); // would deny, but the gate is off
        var preflight = new EpisodeCostPreflight(ledger);

        var result = await preflight.CheckAsync(new EpisodeCostEstimate(1000, 0, 0, 1000), 0);

        Assert.Equal(EpisodePreflightVerdict.Allow, result.Verdict);
        Assert.Equal(0, ledger.CheckCount); // never asked the ledger
    }

    [Fact]
    public async Task Preflight_RealLedger_MonthToDateSpendCountsAgainstCap()
    {
        var ledgerPath = Path.Combine(_dataDir, "cost-ledger.jsonl");
        var ledger = new CostLedger(ledgerPath);
        await ledger.AppendAsync(new CostEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            Category = CostCategories.Tts,
            Provider = "openai",
            Model = "tts-1",
            Usage = new CostUsage("1k-characters", 100),
            EstimatedCost = 4.5,
        });

        var adapter = new CostLedgerAdapter(ledger);
        var preflight = new EpisodeCostPreflight(adapter);

        // 1.00 spend would push 4.50 -> 5.50 over a 5.00 cap: Warn (fits individually).
        var warn = await preflight.CheckAsync(new EpisodeCostEstimate(0, 0, 0, 1.0), 5.0);
        Assert.Equal(EpisodePreflightVerdict.Warn, warn.Verdict);
        Assert.Equal(4.5, warn.MonthToDateSpendUsd, 6);

        // 6.00 alone exceeds the cap: Deny.
        var deny = await preflight.CheckAsync(new EpisodeCostEstimate(0, 0, 0, 6.0), 5.0);
        Assert.Equal(EpisodePreflightVerdict.Deny, deny.Verdict);
    }

    // ---------- EpisodeOutputs ----------

    [Fact]
    public void EpisodeOutputs_UsesResultScreenFilenames()
    {
        var outputs = EpisodeOutputs.For(_projectsDir, Path.Combine(_dir, "exports"), "My Book: Vol 1", 7);

        Assert.EndsWith("My Book_ Vol 1_mixed.wav", outputs.MixedWav);
        Assert.EndsWith("My Book_ Vol 1.mp4", outputs.Mp4);
        Assert.EndsWith("My Book_ Vol 1.srt", outputs.Srt);
        Assert.Equal(
            Path.Combine(StoragePaths.ProjectRootDir(_projectsDir, 7), "images"),
            outputs.ImagesDir);
    }

    // ---------- Fakes ----------

    private sealed class FakeLlm : ILlmCompletionClient
    {
        public Task<string> CompleteAsync(
            string systemPrompt,
            string userPrompt,
            double temperature = 0.7,
            CancellationToken ct = default) =>
            Task.FromResult("""{"chunks":[{"speaker":"NARRATOR","text":"Once upon a time.","emotion":"neutral","intensity":0.5}],"scene":null,"summary":"A story begins."}""");
    }

    private sealed class FakeLedger(CapDecision decision) : IEpisodeCostLedger
    {
        public int CheckCount { get; private set; }

        public Task<CapCheckResult> WouldExceedAsync(double monthlyCapUsd, double estimatedUsd, CancellationToken ct = default)
        {
            CheckCount++;
            return Task.FromResult(new CapCheckResult(
                decision, monthlyCapUsd, MonthToDateSpend: 0, Estimated: estimatedUsd, ProjectedTotal: estimatedUsd));
        }
    }

    private sealed class ShouldNeverRunException : Exception
    {
    }
}