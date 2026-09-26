using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;
using System.Net;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

[Collection(AppPathsCollection.Name)]
public sealed class BatchRendererConcurrencyTests : IDisposable
{
    private readonly string _temp =
        Path.Combine(Path.GetTempPath(), "an-render-" + Guid.NewGuid().ToString("N")[..8]);

    public BatchRendererConcurrencyTests()
    {
        AppPaths.OverridableRoot = _temp;
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        AppPaths.OverridableRoot = AppPaths.Root;
        try { Directory.Delete(_temp, true); } catch { }
    }

    private sealed class WavHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var res = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 })
            };
            res.Content.Headers.ContentType = new("audio/wav");
            return Task.FromResult(res);
        }
    }

    private sealed class SilentProgress : IRenderProgress
    {
        public int Reports;
        public void Report(int chunkId, string status, int done, int total) =>
            Interlocked.Increment(ref Reports);
    }

    private static int Seed(int count)
    {
        var path = Path.Combine(AppPaths.OverridableRoot, "render.db");
        using var db = new NovelDbContext(new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={path}").Options);
        db.Database.EnsureCreated();
        for (var i = 0; i < count; i++)
            db.ScriptRows.Add(new ScriptRow
            {
                Speaker = "ELENA",
                Text = new string('x', 40 + i),
                Emotion = "neutral",
                Status = "pending",
            });
        db.SaveChanges();
        return count;
    }

    private static (BatchRenderer Renderer, IDbContextFactory<NovelDbContext> Factory, TtsGateway Tts)
        Build(int chunkCount)
    {
        var path = Path.Combine(AppPaths.OverridableRoot, "render.db");
        Seed(chunkCount);
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={path}").Options;
        IDbContextFactory<NovelDbContext> factory = new PooledFactory(options);
        var tts = new TtsGateway(new HttpClient(new WavHandler()), "http://127.0.0.1:4200");
        return (new BatchRenderer(tts, factory), factory, tts);
    }

    private sealed class PooledFactory(DbContextOptions<NovelDbContext> options)
        : IDbContextFactory<NovelDbContext>
    {
        public NovelDbContext CreateDbContext() => new(options);
    }

    [Fact]
    public async Task All_chunks_reach_done_and_wav_files_are_written()
    {
        const int n = 12;
        var (renderer, _, tts) = Build(n);
        var progress = new SilentProgress();

        var ids = Enumerable.Range(1, n).ToArray();
        await renderer.RenderPendingAsync(
            new RenderJob(ids, new TtsOptions("local", "auto", "English", "Ryan", null)),
            progress, maxWorkers: 4);

        using var db = new NovelDbContext(new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={Path.Combine(AppPaths.OverridableRoot, "render.db")}").Options);
        var rows = db.ScriptRows.ToList();
        Assert.Equal(n, rows.Count);
        Assert.All(rows, r => Assert.Equal("done", r.Status));
        Assert.Equal(n, progress.Reports);
        for (var i = 1; i <= n; i++)
            Assert.True(File.Exists(Path.Combine(AppPaths.WavDir, $"chunk_{i:D4}.wav")),
                $"chunk_{i:D4}.wav missing");
    }

    [Fact]
    public async Task Semaphore_is_released_so_a_second_run_also_completes()
    {
        var (renderer, _, _) = Build(8);
        var progress = new SilentProgress();
        var ids = Enumerable.Range(1, 8).ToArray();
        var job = new RenderJob(ids, new TtsOptions("local", "auto", "English", "Ryan", null));

        await renderer.RenderPendingAsync(job, progress, maxWorkers: 2);
        await renderer.RenderPendingAsync(job, progress, maxWorkers: 2);

        Assert.Equal(16, progress.Reports);
    }
}
