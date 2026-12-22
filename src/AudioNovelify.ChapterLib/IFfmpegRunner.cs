using System.Diagnostics;
using System.Text;

namespace AudioNovelify.ChapterLib;

/// <summary>Result of a completed ffmpeg run: exit code, stdout, and a bounded stderr tail.</summary>
public sealed record FfmpegResult(int ExitCode, string StdOut, string StdErrTail);

/// <summary>
/// Seam for running ffmpeg. Builders produce argv lists (pure, unit-tested); this
/// runner owns process launching. Injected so tests never spawn processes.
/// Deliberately NOT the Gateway's LlmGateway: this is a local process concern.
/// </summary>
public interface IFfmpegRunner
{
    Task<FfmpegResult> RunAsync(IReadOnlyList<string> argv, CancellationToken ct = default);
}

/// <summary>
/// Default runner: element 0 is the executable, the rest are arguments (no shell).
/// Enforces a timeout (default 30 minutes), drains both pipes concurrently, and keeps
/// only the last <see cref="StdErrTailChars"/> characters of stderr so failures carry
/// ffmpeg's diagnostic without unbounded memory.
/// </summary>
public sealed class LocalFfmpegRunner : IFfmpegRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);

    /// <summary>How much stderr tail is kept for the result.</summary>
    public const int StdErrTailChars = 4000;

    private readonly TimeSpan _timeout;

    public LocalFfmpegRunner(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? DefaultTimeout;
        if (_timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive.");
    }

    public async Task<FfmpegResult> RunAsync(IReadOnlyList<string> argv, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(argv);
        if (argv.Count == 0)
            throw new ArgumentException("argv must contain at least the executable.", nameof(argv));

        var psi = new ProcessStartInfo
        {
            FileName = argv[0],
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        for (var i = 1; i < argv.Count; i++)
            psi.ArgumentList.Add(argv[i]);

        using var proc = new Process { StartInfo = psi };
        using var timeoutCts = new CancellationTokenSource(_timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            proc.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            // Executable missing/not runnable: surface as a failed result, not a crash,
            // so callers can degrade gracefully (e.g. skip the M4B pass).
            return new FfmpegResult(-1, string.Empty, "ffmpeg could not be started: " + ex.Message);
        }

        // Rolling stderr tail: keep only the last StdErrTailChars characters.
        var tail = new CircularTextBuffer(StdErrTailChars);
        var stderrTask = Task.Run(async () =>
        {
            var buffer = new char[4096];
            int read;
            while ((read = await proc.StandardError.ReadAsync(buffer, linked.Token).ConfigureAwait(false)) > 0)
                tail.Append(buffer, 0, read);
        }, CancellationToken.None);

        var stdout = new StringBuilder();
        var stdoutTask = Task.Run(async () =>
        {
            var buffer = new char[4096];
            int read;
            while ((read = await proc.StandardOutput.ReadAsync(buffer, linked.Token).ConfigureAwait(false)) > 0)
                stdout.Append(buffer, 0, read);
        }, CancellationToken.None);

        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            await Task.WhenAll(stderrTask, stdoutTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw new TimeoutException("ffmpeg run timed out after " + _timeout.TotalMinutes + " minutes.");
        }

        return new FfmpegResult(proc.ExitCode, stdout.ToString(), tail.ToString());
    }

    /// <summary>Fixed-capacity rolling character buffer keeping the most recent writes.</summary>
    private sealed class CircularTextBuffer
    {
        private readonly char[] _buffer;
        private int _count;
        private int _start; // index of the oldest character

        public CircularTextBuffer(int capacity)
        {
            _buffer = new char[capacity];
        }

        public void Append(char[] chars, int offset, int count)
        {
            for (var i = 0; i < count; i++)
            {
                _buffer[(_start + _count) % _buffer.Length] = chars[offset + i];
                if (_count < _buffer.Length)
                {
                    _count++;
                }
                else
                {
                    _start = (_start + 1) % _buffer.Length;
                }
            }
        }

        public override string ToString()
        {
            if (_count == 0)
                return string.Empty;
            var ordered = _count < _buffer.Length
                ? new string(_buffer, _start, _count)
                : new string(_buffer, _start, _buffer.Length - _start) + new string(_buffer, 0, _start);
            return ordered;
        }
    }
}

/// <summary>
/// Test seam: records argv lists and returns canned results, in order.
/// </summary>
public sealed class FakeFfmpegRunner : IFfmpegRunner
{
    public List<IReadOnlyList<string>> Calls { get; } = [];

    private readonly Queue<FfmpegResult> _responses = new();
    private FfmpegResult _default = new(0, string.Empty, string.Empty);

    /// <summary>Enqueues a canned result for the next call.</summary>
    public FakeFfmpegRunner OnResult(FfmpegResult result)
    {
        _responses.Enqueue(result);
        return this;
    }

    /// <summary>Result returned once the queue drains.</summary>
    public FakeFfmpegRunner OnDefault(FfmpegResult result)
    {
        _default = result;
        return this;
    }

    public Task<FfmpegResult> RunAsync(IReadOnlyList<string> argv, CancellationToken ct = default)
    {
        Calls.Add(argv);
        var next = _responses.Count > 0 ? _responses.Dequeue() : _default;
        return Task.FromResult(next);
    }
}