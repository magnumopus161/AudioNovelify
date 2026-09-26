using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Hosting;

public sealed class AppHost(
    SidecarProcess sidecar,
    RenderQueue queue,
    BatchRenderer renderer,
    JobStore jobs,
    IDbContextFactory<NovelDbContext> dbFactory,
    UiProgress progress) : IAsyncDisposable
{
    private CancellationTokenSource _cts = new();
    private Task _loop = Task.CompletedTask;

    public string? LastStartupError { get; private set; }

    public async Task StartAsync()
    {
        Directory.CreateDirectory(AppPaths.OverridableRoot);
        File.AppendAllText(AppPaths.StartupLog, "App started.\n");
        await using (var db = await dbFactory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();
        await jobs.ResetStuckGeneratingAsync();
        sidecar.Start();
        if (!await sidecar.WaitForReadyAsync())
        {
            LastStartupError = $"Sidecar did not become ready: {sidecar.LastError ?? "unknown reason"}";
            File.AppendAllText(AppPaths.StartupLog, LastStartupError + "\n");
            return;
        }
        LastStartupError = null;
        File.AppendAllText(AppPaths.StartupLog, "Sidecar ready.\n");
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
