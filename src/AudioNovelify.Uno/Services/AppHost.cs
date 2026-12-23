using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using Watchdog = AudioNovelify.RenderWatchdog.RenderWatchdog;

namespace AudioNovelify.Uno.Services;

public sealed class AppHost(
    TtsGateway tts,
    Func<TtsProviderSettings> ttsSettings,
    RenderQueue queue,
    BatchRenderer renderer,
    JobStore jobs,
    UiProgress progress,
    string logDir,
    string? startupWarning = null,
    Watchdog? watchdog = null) : IAsyncDisposable
{
    private static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _cts = new();
    private readonly string _logPath = Path.Combine(logDir, "startup.log");
    private Task _loop = Task.CompletedTask;
    private Task _watchdogLoop = Task.CompletedTask;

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
            // The render loop has not started yet, so any row still 'generating' is orphaned.
            if (watchdog is not null)
                await watchdog.ReleaseOrphanedAsync(_cts.Token);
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
                await queue.ProcessAsync(
                    renderer,
                    progress,
                    ex => LogAsync($"Render job failed: {ex.Message}"),
                    _cts.Token);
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
        if (watchdog is not null)
            _watchdogLoop = Task.Run(() => RunWatchdogAsync(watchdog));

        await RefreshTtsStatusAsync(_cts.Token);
    }

    private async Task RunWatchdogAsync(Watchdog sweeper)
    {
        using var timer = new PeriodicTimer(WatchdogInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token))
            {
                try
                {
                    foreach (var finding in await sweeper.SweepAsync(_cts.Token))
                    {
                        await LogAsync($"Render watchdog: chunk {finding.RowId} exceeded {finding.Expected}.");
                        progress.Report(finding.RowId, "error", 0, 0); // 0/0: not part of a job's count.
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await LogAsync($"Render watchdog sweep failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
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
            await _watchdogLoop;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Render loop ended during shutdown: {ex.Message}");
        }
        _cts.Dispose();
    }
}
