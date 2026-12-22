using Xunit;

namespace AudioNovelify.ExportKit.Tests;

public class ExportOrchestratorTests : IDisposable
{
    private readonly string _dir;

    public ExportOrchestratorTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "exportkit-orch", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string FilePath(string name) => Path.Combine(_dir, name);

    /// <summary>A task that writes its output when run; counts runs.</summary>
    private sealed class FakeTask(string id, string path, Func<CancellationToken, Task>? run = null,
        long minBytes = 1, bool isDir = false) : IExportTask
    {
        public int RunCount { get; private set; }
        public string Id { get; } = id;
        public string Description => id;
        public string OutputPath { get; } = path;
        public bool OutputIsDirectory => isDir;
        public long MinimumValidBytes => minBytes;

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            RunCount++;
            if (run is not null) await run(cancellationToken);
            else if (!OutputIsDirectory) await File.WriteAllTextAsync(OutputPath, "content", cancellationToken);
        }
    }

    [Fact]
    public async Task RunAsync_CompletesAllTasksInOrder()
    {
        var order = new List<string>();
        var a = new FakeTask("a", FilePath("a.txt"), async ct =>
        { order.Add("a"); await File.WriteAllTextAsync(FilePath("a.txt"), "A", ct); });
        var b = new FakeTask("b", FilePath("b.txt"), ct => { order.Add("b"); return Task.CompletedTask; });
        // b never writes its file, so force completion by pre-seeding AFTER a runs? Simpler:
        // b's default run writes on first execution only when run==null; here run is set,
        // so give b a real writer via delegate that writes then records.
        b = new FakeTask("b", FilePath("b.txt"), ct =>
        { order.Add("b"); return File.WriteAllTextAsync(FilePath("b.txt"), "B", ct); });

        var result = await new ExportOrchestrator().RunAsync([a, b]);

        Assert.True(result.Succeeded);
        Assert.False(result.Cancelled);
        Assert.Equal(["a", "b"], order);
        Assert.All(result.Results, r => Assert.Equal(ExportTaskStatus.Completed, r.Status));
        Assert.Equal(1, a.RunCount);
        Assert.Equal(1, b.RunCount);
    }

    [Fact]
    public async Task RunAsync_SkipsTaskWithValidExistingOutput()
    {
        var path = FilePath("done.txt");
        await File.WriteAllTextAsync(path, new string('x', 100));
        var task = new FakeTask("done", path, minBytes: 50);

        var result = await new ExportOrchestrator().RunAsync([task]);

        Assert.True(result.Succeeded);
        Assert.Equal(ExportTaskStatus.Skipped, result.Results[0].Status);
        Assert.Equal(0, task.RunCount);
        Assert.Equal(100, result.Results[0].OutputBytes);
        Assert.Equal(new string('x', 100), await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task RunAsync_RerunsTaskWhoseOutputIsBelowThreshold()
    {
        var path = FilePath("partial.txt");
        await File.WriteAllTextAsync(path, "x"); // 1 byte, threshold 50
        var task = new FakeTask("partial", path, run: ct => File.WriteAllTextAsync(path, "full content", ct), minBytes: 50);

        var result = await new ExportOrchestrator().RunAsync([task]);

        Assert.True(result.Succeeded);
        Assert.Equal(ExportTaskStatus.Completed, result.Results[0].Status);
        Assert.Equal(1, task.RunCount);
        Assert.Equal("full content", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task RunAsync_DirectoryOutputValidWhenNonEmpty()
    {
        var dir = Path.Combine(_dir, "pack");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "feed.xml"), "<rss/>");
        var task = new FakeTask("pack", dir, isDir: true);

        var result = await new ExportOrchestrator().RunAsync([task]);

        Assert.Equal(ExportTaskStatus.Skipped, result.Results[0].Status);
        Assert.Equal(0, task.RunCount);
    }

    [Fact]
    public async Task RunAsync_EmptyDirectoryOutputIsNotValid()
    {
        var dir = Path.Combine(_dir, "empty-pack");
        Directory.CreateDirectory(dir);
        var task = new FakeTask("pack", dir, isDir: true);

        var result = await new ExportOrchestrator().RunAsync([task]);

        Assert.Equal(ExportTaskStatus.Completed, result.Results[0].Status);
        Assert.Equal(1, task.RunCount);
    }

    [Fact]
    public async Task RunAsync_SecondRunSkipsFirstRunsOutput_ResumeScenario()
    {
        var orchestrator = new ExportOrchestrator();
        var t1 = new FakeTask("one", FilePath("one.txt"));
        var t2 = new FakeTask("two", FilePath("two.txt"));

        var first = await orchestrator.RunAsync([t1, t2]);
        Assert.True(first.Succeeded);
        Assert.Equal(1, t1.RunCount);
        Assert.Equal(1, t2.RunCount);

        // Re-run the same list: everything is already valid, nothing re-runs.
        var second = await orchestrator.RunAsync([t1, t2]);
        Assert.True(second.Succeeded);
        Assert.Equal(1, t1.RunCount);
        Assert.Equal(1, t2.RunCount);
        Assert.All(second.Results, r => Assert.Equal(ExportTaskStatus.Skipped, r.Status));
    }

    [Fact]
    public async Task RunAsync_StopsAfterFirstFailure_LaterTasksRecordedNotRun()
    {
        var failing = new FakeTask("bad", FilePath("bad.txt"),
            ct => throw new InvalidOperationException("boom"), minBytes: 10);
        var after = new FakeTask("after", FilePath("after.txt"));

        var events = new List<ExportTaskResult>();
        var orchestrator = new ExportOrchestrator();
        orchestrator.TaskEvent += e => events.Add(e);

        var result = await orchestrator.RunAsync([failing, after]);

        Assert.False(result.Succeeded);
        Assert.False(result.Cancelled);
        Assert.Equal(ExportTaskStatus.Failed, result.Results[0].Status);
        Assert.Equal("boom", result.Results[0].Error);
        Assert.Equal(ExportTaskStatus.Cancelled, result.Results[1].Status);
        Assert.Contains("failed", result.Results[1].Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, after.RunCount);
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public async Task RunAsync_CancellationBeforeRun_RecordedAsCancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var task = new FakeTask("never", FilePath("never.txt"));

        var result = await new ExportOrchestrator().RunAsync([task], cts.Token);

        Assert.False(result.Succeeded);
        Assert.True(result.Cancelled);
        Assert.Equal(ExportTaskStatus.Cancelled, result.Results[0].Status);
        Assert.Equal(0, task.RunCount);
    }

    [Fact]
    public async Task RunAsync_CancellationDuringRun_PropagatesAsCancelledAndStops()
    {
        var cts = new CancellationTokenSource();
        var first = new FakeTask("slow", FilePath("slow.txt"), async ct =>
        {
            await cts.CancelAsync();
            await Task.Delay(50, ct); // observes cancellation -> OperationCanceledException
        });
        var second = new FakeTask("after", FilePath("after.txt"));

        var result = await new ExportOrchestrator().RunAsync([first, second], cts.Token);

        Assert.False(result.Succeeded);
        Assert.True(result.Cancelled);
        Assert.Equal(ExportTaskStatus.Cancelled, result.Results[0].Status);
        Assert.Equal(ExportTaskStatus.Cancelled, result.Results[1].Status);
        Assert.Equal(0, second.RunCount);
    }

    [Fact]
    public async Task RunAsync_RaisesTaskEventPerTask()
    {
        var events = new List<ExportTaskResult>();
        var orchestrator = new ExportOrchestrator();
        orchestrator.TaskEvent += e => events.Add(e);

        await orchestrator.RunAsync([
            new FakeTask("a", FilePath("a.txt")),
            new FakeTask("b", FilePath("b.txt")),
        ]);

        Assert.Equal(["a", "b"], events.Select(e => e.TaskId));
        Assert.All(events, e => Assert.Equal(ExportTaskStatus.Completed, e.Status));
    }

    [Fact]
    public async Task RunAsync_RejectsNullList()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => new ExportOrchestrator().RunAsync(null!));
    }

    [Fact]
    public void IsOutputValid_OverloadsAgree()
    {
        var path = FilePath("f.txt");
        File.WriteAllText(path, "0123456789");

        Assert.True(ExportOrchestrator.IsOutputValid(path, isDirectory: false, 10));
        Assert.False(ExportOrchestrator.IsOutputValid(path, isDirectory: false, 11));
        Assert.False(ExportOrchestrator.IsOutputValid(FilePath("missing.txt"), false, 1));

        var task = new FakeTask("f", path, minBytes: 10);
        Assert.True(ExportOrchestrator.IsOutputValid(task));
    }
}