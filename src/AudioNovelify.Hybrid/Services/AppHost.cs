using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;

namespace AudioNovelify.Hybrid.Services;

public sealed class AppHost(
    SidecarProcess sidecar,
    RenderQueue queue,
    BatchRenderer renderer,
    JobStore jobs,
    NovelDbContext db,
    UiProgress progress) : IAsyncDisposable
{
    private CancellationTokenSource _cts = new();
    private Task _loop = Task.CompletedTask;

    public async Task StartAsync()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioNovelify");
        Directory.CreateDirectory(dir);
        File.AppendAllText(Path.Combine(dir, "startup.log"), "App started.\n");
        await db.Database.EnsureCreatedAsync();
        await jobs.ResetStuckGeneratingAsync();
        sidecar.Start();
        if (!await sidecar.WaitForReadyAsync())
            throw new InvalidOperationException("Sidecar did not become ready.");
        _loop = Task.Run(async () =>
        {
            await foreach (var job in queue.ReadAllAsync(_cts.Token))
                await renderer.RenderPendingAsync(job, progress, ct: _cts.Token);
        });
    }

    public async ValueTask DisposeAsync()
    {
        queue.Complete();
        await _cts.CancelAsync();
        try { await _loop; } catch { }
        sidecar.Dispose();
        _cts.Dispose();
    }
}
