using System.Diagnostics;

namespace AudioNovelify.Gateway;

public sealed class SidecarProcess(string exe, string args, string healthUrl) : IDisposable
{
    private Process? _proc;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };

    public bool IsRunning => _proc is not null && !_proc.HasExited;

    public string HealthUrl { get; } = healthUrl;

    public void Start()
    {
        // Dispose any previously started process first; otherwise a double-Start
        // orphans the old one with no handle to ever stop it.
        if (_proc is not null)
        {
            try
            {
                if (!_proc.HasExited)
                    _proc.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Failed to stop previous sidecar process: {ex.Message}");
            }
            _proc.Dispose();
        }

        _proc = Process.Start(new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        });
    }

    public async Task<bool> WaitForReadyAsync(int tries = 30, CancellationToken ct = default)
    {
        for (var i = 0; i < tries; i++)
        {
            try
            {
                using var res = await _http.GetAsync(HealthUrl, ct);
                if (res.IsSuccessStatusCode)
                    return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Trace.TraceWarning($"Sidecar health check failed: {ex.Message}");
            }
            await Task.Delay(1000, ct);
        }
        return false;
    }

    public void Stop()
    {
        try
        {
            if (_proc is not null && !_proc.HasExited)
            {
                _proc.Kill(entireProcessTree: true);
                _proc.WaitForExit(5000);
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Failed to stop sidecar process: {ex.Message}");
        }
    }

    public void Dispose()
    {
        Stop();
        _proc?.Dispose();
        _http.Dispose();
    }
}
