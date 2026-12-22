using AudioNovelify.CostStudio;
using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Qa;
using AudioNovelify.Infrastructure.Takes;
using AudioNovelify.Uno.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Sdk;

namespace AudioNovelify.Dashboard.Tests;

/// <summary>
/// BatchDashboardService against a real temp-file SQLite database and real
/// stores (ProjectStore, TakeStore, QaReportStore, CostLedger) - no in-memory
/// provider, so the snapshot math runs over production-shaped data.
/// </summary>
public class BatchDashboardServiceTests : IAsyncLifetime
{
    private string _dir = "";
    private string _dbPath = "";
    private SimpleDbContextFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "an-dashboard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "test.db");

        var options = SqliteStorageHelper.CreateDbOptions(_dbPath, pooling: false);
        _factory = new SimpleDbContextFactory(options);
        await NovelDbInitializer.EnsureSchemaAsync(_factory);
    }

    public async Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task BuildAsync_aggregatesChunksQaTakesCostAndRuns()
    {
        var projects = new ProjectStore(_factory);
        var takes = new TakeStore(_factory);
        var project = await projects.CreateProjectAsync("Dashboard Book", "desc");

        // Script rows across every status bucket.
        var rows = await projects.ReplaceScriptAsync(project.Id,
        [
            new ScriptChunk(0, "A", "One two three.", "neutral", 0, "", "pending"),
            new ScriptChunk(0, "A", "Four five six.", "neutral", 0, "", "pending"),
            new ScriptChunk(0, "B", "Seven eight nine.", "neutral", 0, "", "pending"),
            new ScriptChunk(0, "B", "Ten eleven twelve.", "neutral", 0, "", "pending"),
            new ScriptChunk(0, "B", "Thirteen fourteen.", "neutral", 0, "", "pending"),
        ]);
        await SetStatuses(rows.Select((r, i) => (r.Id, i switch
        {
            0 => "done",
            1 => "done",
            2 => "error",
            3 => "pending",
            _ => "generating",
        })));

        // QA report for the project data dir.
        var projectDataDir = Path.Combine(_dir, "projects", $"project_{project.Id}");
        var qaStore = new QaReportStore(projectDataDir);
        await qaStore.AppendAsync(new QaVerdict(QaStatus.Ok, [], 1200), rows[0].Id);
        await qaStore.AppendAsync(new QaVerdict(QaStatus.Flag, ["Clipping(1.00%)"], 1100), rows[1].Id);
        await qaStore.AppendAsync(new QaVerdict(QaStatus.Flag, ["HardClipping(run=5)", "SilenceAtEnd(400ms)"], 900), rows[2].Id);
        await qaStore.AppendAsync(new QaVerdict(QaStatus.Error, ["UnreadableWav(IOException)"], 0), rows[3].Id);

        // Takes: two families, one superseded (inactive).
        await takes.SaveTakeAsync("hash-a", "vp-1", Path.Combine(_dir, "a1.wav"), active: true);
        await takes.SaveTakeAsync("hash-a", "vp-1", Path.Combine(_dir, "a2.wav"), active: true); // deactivates a1
        await takes.SaveTakeAsync("hash-b", "vp-1", Path.Combine(_dir, "b1.wav"), active: true);

        // Cost ledger: two entries for this project, one for another, one malformed.
        var ledger = new CostLedger(Path.Combine(_dir, "ledger.jsonl"));
        await ledger.AppendAsync(new CostEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            Category = CostCategories.Tts,
            Provider = "openai",
            Model = "tts-1",
            Usage = new CostUsage("1k-characters", 100),
            EstimatedCost = 1.5,
            ProjectId = project.Id.ToString(),
        });
        await ledger.AppendAsync(new CostEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            EstimatedCost = 0.25,
            ProjectId = project.Id.ToString(),
        });
        await ledger.AppendAsync(new CostEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            EstimatedCost = 9.99,
            ProjectId = "999999",
        });
        await File.AppendAllTextAsync(ledger.LedgerPath, "{ this is not json ]\n");

        // Pipeline runs for this project (and one for another project).
        await SeedPipelineRuns(project.Id, otherProjectRuns: 1);

        var service = new BatchDashboardService(_factory, projects, takes, ledger)
        {
            ProjectDataDir = id => Path.Combine(_dir, "projects", $"project_{id}"),
        };

        var snapshot = await service.BuildAsync(project.Id);

        Assert.Equal(project.Id, snapshot.ProjectId);
        Assert.Equal("Dashboard Book", snapshot.ProjectName);

        Assert.Equal(2, snapshot.Chunks.Done);
        Assert.Equal(1, snapshot.Chunks.Error);
        Assert.Equal(1, snapshot.Chunks.Pending);
        Assert.Equal(1, snapshot.Chunks.Generating);
        Assert.Equal(0, snapshot.Chunks.Other);
        Assert.Equal(5, snapshot.Chunks.Total);

        Assert.Equal(1, snapshot.Qa.Ok);
        Assert.Equal(2, snapshot.Qa.Flag);
        Assert.Equal(1, snapshot.Qa.Error);
        Assert.Equal(4, snapshot.Qa.Total);

        Assert.Equal(3, snapshot.TakeCount);
        Assert.Equal(2, snapshot.ActiveTakeCount);

        Assert.Equal(2, snapshot.Cost.EntryCount);
        Assert.Equal(1.75, snapshot.Cost.TotalCost, 3); // 1.50 + 0.25, other project and malformed line excluded

        Assert.Equal(2, snapshot.PipelineRuns.Count); // newest first
        Assert.True(snapshot.PipelineRuns[0].RunId > snapshot.PipelineRuns[1].RunId);
        Assert.All(snapshot.PipelineRuns, r => Assert.Contains(r.Status, new[]
            { PipelineRunStatus.Pending, PipelineRunStatus.Completed, PipelineRunStatus.Failed }));
    }

    [Fact]
    public async Task BuildAsync_withoutLedgerOrQaDir_returnsZeroedSections()
    {
        var projects = new ProjectStore(_factory);
        var takes = new TakeStore(_factory);
        var project = await projects.CreateProjectAsync("No Extras");

        var service = new BatchDashboardService(_factory, projects, takes); // no ledger, default ProjectDataDir
        var snapshot = await service.BuildAsync(project.Id);

        Assert.Equal(0, snapshot.Cost.TotalCost);
        Assert.Equal(0, snapshot.Cost.EntryCount);
        Assert.Equal(0, snapshot.Qa.Total);
        Assert.Equal(0, snapshot.Chunks.Total);
        Assert.Empty(snapshot.PipelineRuns);
        Assert.Equal("No Extras", snapshot.ProjectName);
    }

    [Fact]
    public async Task BuildAsync_missingProject_doesNotThrow()
    {
        var projects = new ProjectStore(_factory);
        var takes = new TakeStore(_factory);
        var service = new BatchDashboardService(_factory, projects, takes);

        var snapshot = await service.BuildAsync(4242);
        Assert.Equal("(deleted project)", snapshot.ProjectName);
        Assert.Equal(0, snapshot.Chunks.Total);
    }

    // ---- helpers ----

    private async Task SetStatuses(IEnumerable<(int Id, string Status)> statuses)
    {
        await SqliteStorageHelper.ExecuteWriteAsync(_factory, async db =>
        {
            foreach (var (id, status) in statuses)
            {
                await db.ScriptRows.Where(r => r.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, status));
            }
        });
    }

    private async Task SeedPipelineRuns(int projectId, int otherProjectRuns)
    {
        await SqliteStorageHelper.ExecuteWriteAsync(_factory, async db =>
        {
            for (var i = 0; i < 2; i++)
            {
                db.PipelineRuns.Add(new PipelineRunRow
                {
                    ProjectId = projectId,
                    Status = i == 0 ? PipelineRunStatus.Completed : PipelineRunStatus.Failed,
                    CurrentStage = i == 0 ? "video" : "tts",
                    CostSpent = i == 0 ? 0.5 : 1.25,
                    CreatedAtUtc = DateTime.UtcNow.AddMinutes(-i),
                });
            }
            for (var i = 0; i < otherProjectRuns; i++)
            {
                db.PipelineRuns.Add(new PipelineRunRow { ProjectId = 999999 });
            }
            await db.SaveChangesAsync();
        });
    }
}