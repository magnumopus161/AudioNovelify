using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;

namespace AudioNovelify.Uno.Services;

public sealed class AppHost(
    SidecarProcess sidecar,
    RenderQueue queue,
    BatchRenderer renderer,
    NovelDbContext db,
    JobStore jobs,
    UiProgress progress,
    string logDir) : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly string _logPath = Path.Combine(logDir, "startup.log");
    private Task _loop = Task.CompletedTask;

    public string SidecarStatus { get; private set; } = "Starting sidecar...";
    public event Action<string>? SidecarStatusChanged;

    public async Task StartAsync()
    {
        Directory.CreateDirectory(logDir);
        await LogAsync("App started.");

        await db.Database.EnsureCreatedAsync(_cts.Token);
        await jobs.ResetStuckGeneratingAsync(_cts.Token);

        _loop = Task.Run(async () =>
        {
            try
            {
                await foreach (var job in queue.ReadAllAsync(_cts.Token))
                    await renderer.RenderPendingAsync(job, progress, ct: _cts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                await LogAsync($"Render loop failed: {ex.Message}");
            }
        }, _cts.Token);

        try
        {
            SetSidecarStatus("Starting sidecar...");
            sidecar.Start();
            if (await sidecar.WaitForReadyAsync(tries: 10, ct: _cts.Token))
            {
                SetSidecarStatus("Sidecar ready (127.0.0.1:4200)");
            }
            else
            {
                await LogAsync($"Sidecar did not become ready at {sidecar.HealthUrl}.");
                SetSidecarStatus("Sidecar offline (start engine/shim.py on :4200)");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            await LogAsync($"Failed to start sidecar process: {ex.Message}");
            SetSidecarStatus($"Sidecar offline ({ex.Message})");
        }
    }

    private Task LogAsync(string message) =>
        File.AppendAllTextAsync(_logPath, $"{DateTimeOffset.UtcNow:O} {message}\n", _cts.Token);

    private void SetSidecarStatus(string status)
    {
        SidecarStatus = status;
        SidecarStatusChanged?.Invoke(status);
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
