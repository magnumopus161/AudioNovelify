using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.TtsResilience;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Net;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

/// <summary>Resilient TTS transport, render cancel/resume and the per-chunk watchdog budget.</summary>
public sealed class RenderCancelAndResilienceTests : IDisposable
{
    private static readonly TtsResilienceOptions Fast = new()
    {
        BaseBackoff = TimeSpan.FromMilliseconds(1),
        MinRequestInterval = TimeSpan.Zero,
    };

    private readonly string _dir;
    private readonly SimpleDbContextFactory _factory;

    public RenderCancelAndResilienceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "audionovelify-cancel-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _factory = new SimpleDbContextFactory(new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_dir, "novel.db")}")
            .Options);
        NovelDbInitializer.EnsureSchemaAsync(_factory).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private sealed class Handler(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) =>
            respond(Interlocked.Increment(ref _calls), ct);
    }

    private sealed class NoProgress : IRenderProgress
    {
        public void Report(int chunkId, string status, int done, int total) { }
    }

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };

    private static async Task<HttpResponseMessage> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return Ok();
    }

    private BatchRenderer Renderer(Handler handler) => new(
        new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200", Fast), _factory, _dir);

    private async Task<(int ProjectId, List<int> Ids)> SeedAsync(int count)
    {
        var store = new ProjectStore(_factory);
        var project = await store.CreateProjectAsync("p", "");
        var rows = await store.ReplaceScriptAsync(project.Id, Enumerable.Range(0, count)
            .Select(i => new ScriptChunk(i, "A", $"Line {i}.", "neutral", 0.5, "", "pending"))
            .ToArray());
        return (project.Id, rows.Select(r => r.Id).ToList());
    }

    private async Task<List<ScriptRow>> RowsAsync()
    {
        await using var db = _factory.CreateDbContext();
        return await db.ScriptRows.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
    }

    private static RenderJob Job(int projectId, List<int> ids, TaskCompletionSource<bool>? completion = null) =>
        new(ids, new TtsOptions("local", "auto", "English", "Ryan", null), ProjectId: projectId, Completion: completion);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached");
            await Task.Delay(10);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task SpeakAsync_retries_transient_failures(HttpStatusCode status)
    {
        var handler = new Handler((call, _) => Task.FromResult(call == 1 ? new HttpResponseMessage(status) : Ok()));
        var tts = new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200", Fast);

        var wav = await tts.SpeakAsync(
            new ScriptChunk(1, "A", "Hi.", "neutral", 0.5, "", "pending"),
            new TtsOptions("local", "auto", "English", "Ryan", null));

        Assert.Equal(new byte[] { 1, 2, 3 }, wav);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Cancel_returns_rows_to_pending_and_a_later_job_resumes_them()
    {
        var (projectId, ids) = await SeedAsync(6);
        var hang = true;
        var handler = new Handler((_, ct) => hang ? Hang(ct) : Task.FromResult(Ok()));
        var renderer = Renderer(handler);
        var queue = new RenderQueue();
        var loop = queue.ProcessAsync(renderer, new NoProgress());

        var completion = new TaskCompletionSource<bool>();
        queue.Enqueue(Job(projectId, ids, completion));
        await WaitUntilAsync(() => handler.Calls > 0);
        queue.Cancel(projectId);
        await WaitUntilAsync(() => !queue.IsActive(projectId));

        Assert.True(completion.Task.IsCanceled);
        Assert.All(await RowsAsync(), r =>
        {
            Assert.Equal("pending", r.Status);
            Assert.Null(r.StartedAtUtc);
        });

        hang = false;
        queue.Enqueue(Job(projectId, ids));
        queue.Complete();
        await loop;

        Assert.All(await RowsAsync(), r => Assert.Equal("done", r.Status));
    }

    [Fact]
    public async Task Cancel_drops_queued_jobs_of_that_project_only()
    {
        var (first, firstIds) = await SeedAsync(1);
        var (second, secondIds) = await SeedAsync(1);
        var queue = new RenderQueue();
        queue.Enqueue(Job(first, firstIds));
        queue.Enqueue(Job(second, secondIds));
        queue.Cancel(first);
        queue.Complete();

        await queue.ProcessAsync(Renderer(new Handler((_, _) => Task.FromResult(Ok()))), new NoProgress());

        Assert.Equal(["pending", "done"], (await RowsAsync()).Select(r => r.Status));
    }

    [Fact]
    public async Task ProcessAsync_completes_the_job_completion()
    {
        var (projectId, ids) = await SeedAsync(1);
        var completion = new TaskCompletionSource<bool>();
        var queue = new RenderQueue();
        queue.Enqueue(Job(projectId, ids, completion));
        queue.Complete();

        await queue.ProcessAsync(Renderer(new Handler((_, _) => Task.FromResult(Ok()))), new NoProgress());

        Assert.True(completion.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Chunk_that_overruns_its_budget_is_marked_error()
    {
        var (projectId, ids) = await SeedAsync(1);
        DateTime? leaseWhileRendering = null;
        var handler = new Handler(async (_, ct) =>
        {
            leaseWhileRendering = (await RowsAsync())[0].StartedAtUtc;
            return await Hang(ct);
        });
        var renderer = Renderer(handler);
        renderer.ChunkTimeout = _ => TimeSpan.FromSeconds(1);

        await renderer.RenderPendingAsync(Job(projectId, ids), new NoProgress());

        Assert.NotNull(leaseWhileRendering); // what the watchdog sweep measures
        var row = Assert.Single(await RowsAsync());
        Assert.Equal("error", row.Status);
        Assert.Null(row.StartedAtUtc);
    }
}
