using System.Diagnostics;

namespace AudioNovelify.Distribution;

/// <summary>Result of a completed ffmpeg run (mirrors VisualExport's shape, kept local).</summary>
public sealed record FfmpegRunResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// Seam for running ffmpeg. Profiles build argv lists (pure, unit-tested); this runner
/// owns process launching. Injected so tests never spawn processes.
/// </summary>
public interface IFfmpegProcessRunner
{
    Task<FfmpegRunResult> RunAsync(IReadOnlyList<string> argv, CancellationToken ct = default);
}

/// <summary>
/// Real process runner: element 0 is the executable, the rest are arguments.
/// Drains both pipes concurrently; non-zero exit is returned, not thrown, so the
/// caller decides how to report it in the manifest.
/// </summary>
public sealed class FfmpegProcessRunner : IFfmpegProcessRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);

    public async Task<FfmpegRunResult> RunAsync(IReadOnlyList<string> argv, CancellationToken ct = default)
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
        using var timeoutCts = new CancellationTokenSource(DefaultTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        proc.Start();
        var stderrTask = proc.StandardError.ReadToEndAsync(linked.Token);
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(linked.Token);

        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw new TimeoutException("ffmpeg run timed out after " + DefaultTimeout.TotalMinutes + " minutes.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new FfmpegRunResult(proc.ExitCode, stdout, stderr);
    }
}

/// <summary>Test seam: records argv lists and returns canned results, in order.</summary>
public sealed class RecordingFfmpegRunner : IFfmpegProcessRunner
{
    private readonly Queue<Func<IReadOnlyList<string>, FfmpegRunResult>> _responses = new();

    public List<IReadOnlyList<string>> Calls { get; } = [];

    /// <summary>Enqueues a canned result for the next call.</summary>
    public RecordingFfmpegRunner OnResult(int exitCode, string stdout = "", string stderr = "")
    {
        _responses.Enqueue(_ => new FfmpegRunResult(exitCode, stdout, stderr));
        return this;
    }

    public Task<FfmpegRunResult> RunAsync(IReadOnlyList<string> argv, CancellationToken ct = default)
    {
        Calls.Add(argv);
        var next = _responses.Count > 0
            ? _responses.Dequeue()
            : _ => new FfmpegRunResult(0, string.Empty, string.Empty);
        return Task.FromResult(next(argv));
    }
}