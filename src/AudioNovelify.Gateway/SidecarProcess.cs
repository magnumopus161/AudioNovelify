using System.Diagnostics;
using System.Text;

namespace AudioNovelify.Gateway;

public sealed class SidecarProcess(string exe, string args, string healthUrl) : IDisposable
{
    private Process? _proc;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly StringBuilder _stderr = new();
    private readonly object _stderrLock = new();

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
            if (_proc is not null)
                PumpStderr(_proc);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            throw;
        }
    }

    private void PumpStderr(Process proc) => _ = Task.Run(async () =>
    {
        try
        {
            while (await proc.StandardError.ReadLineAsync() is { } line)
            {
                lock (_stderrLock)
                {
                    _stderr.AppendLine(line);
                    if (_stderr.Length > 8192) _stderr.Clear();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Expected once the sidecar is killed during shutdown.
        }
    });

    private string StderrTail()
    {
        lock (_stderrLock)
        {
            var text = _stderr.ToString().Trim();
            if (text.Length == 0) return string.Empty;
            return " | sidecar stderr: " + (text.Length > 400 ? text[^400..] : text);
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
                LastError = ex.Message + StderrTail();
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
