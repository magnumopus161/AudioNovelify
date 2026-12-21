using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;

namespace AudioNovelify.Uno.Services;

public sealed class AppHost(
    TtsGateway tts,
    Func<TtsProviderSettings> ttsSettings,
    RenderQueue queue,
    BatchRenderer renderer,
    JobStore jobs,
    UiProgress progress,
    string logDir,
    string? startupWarning = null) : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly string _logPath = Path.Combine(logDir, "startup.log");
    private Task _loop = Task.CompletedTask;

    public string TtsStatus { get; private set; } = "Checking Cloud TTS...";
    public event Action<string>? TtsStatusChanged;

    public async Task StartAsync()
    {
        try
        {
            Directory.CreateDirectory(logDir);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed creating log directory '{logDir}': {ex.Message}");
        }

        await LogAsync("App started.");
        if (!string.IsNullOrWhiteSpace(startupWarning))
            await LogAsync(startupWarning);

        try
        {
            await jobs.ResetStuckGeneratingAsync(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await LogAsync($"Startup DB recovery warning: {ex.Message}");
        }

        var loop = Task.Run(async () =>
        {
            try
            {
                await foreach (var job in queue.ReadAllAsync(_cts.Token))
                    await renderer.RenderPendingAsync(job, progress, ct: _cts.Token);
            }
            catch (OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceInformation("Render loop canceled.");
            }
            catch (Exception ex)
            {
                await LogAsync($"Render loop failed: {ex.Message}");
            }
        }, _cts.Token);

        // Observe faults outside DisposeAsync so a loop failure is never an unobserved task
        // if DisposeAsync is skipped or races past it.
        _ = loop.ContinueWith(
            t => System.Diagnostics.Trace.TraceError(
                $"Render loop faulted: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
        _loop = loop;

        await RefreshTtsStatusAsync(_cts.Token);
    }

    public async Task<(bool Ok, string Message)> RefreshTtsStatusAsync(CancellationToken ct = default)
    {
        try
        {
            var current = ttsSettings();
            var (ok, message) = await tts.TestConnectionAsync(ct);
            if (!ok)
                await LogAsync($"Cloud TTS status ({current.Provider}): {message}");
            SetTtsStatus(message);
            return (ok, message);
        }
        catch (OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceInformation("Cloud TTS status check canceled.");
            return (false, TtsStatus);
        }
        catch (Exception ex)
        {
            var msg = $"Cloud TTS unreachable ({ex.Message})";
            await LogAsync(msg);
            SetTtsStatus(msg);
            return (false, msg);
        }
    }

    private async Task LogAsync(string message)
    {
        try
        {
            Directory.CreateDirectory(logDir);
            await File.AppendAllTextAsync(_logPath, $"{DateTimeOffset.UtcNow:O} {message}\n", CancellationToken.None);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed writing startup.log '{_logPath}': {ex.Message}");
        }
    }

    private void SetTtsStatus(string status)
    {
        TtsStatus = status;
        TtsStatusChanged?.Invoke(status);
    }

    public async ValueTask DisposeAsync()
    {
        queue.Complete();
        await _cts.CancelAsync();
        try
        {
            await _loop;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Render loop ended during shutdown: {ex.Message}");
        }
        _cts.Dispose();
    }
}
