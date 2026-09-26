using System.Diagnostics;

namespace AudioNovelify.Gateway;

public sealed class SidecarProcess(string exe, string args, string healthUrl) : IDisposable
{
    private Process? _proc;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };

    public bool IsRunning => _proc is not null && !_proc.HasExited;

    public string HealthUrl { get; } = healthUrl;

    public string? LastError { get; private set; }

    public void Start()
    {
        try
        {
            _proc = Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            });
            LastError = _proc is null ? "Process.Start returned null." : null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            throw;
        }
    }

    public async Task<bool> WaitForReadyAsync(int tries = 30, CancellationToken ct = default)
    {
        for (var i = 0; i < tries; i++)
        {
            try
            {
                using var res = await _http.GetAsync(HealthUrl, ct);
                if (res.IsSuccessStatusCode)
                {
                    LastError = null;
                    return true;
                }
                LastError = $"Health probe returned {(int)res.StatusCode}.";
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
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
        catch { }
    }

    public void Dispose()
    {
        Stop();
        _proc?.Dispose();
        _http.Dispose();
    }
}
