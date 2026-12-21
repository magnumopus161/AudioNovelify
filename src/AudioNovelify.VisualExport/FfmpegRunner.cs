using System.Diagnostics;
using System.Text;

namespace AudioNovelify.VisualExport;

public sealed class FfmpegProcessException : Exception
{
    public int ExitCode { get; }
    public string StderrTail { get; }

    public FfmpegProcessException(string message, int exitCode, string stderrTail)
        : base(message)
    {
        ExitCode = exitCode;
        StderrTail = stderrTail;
    }
}

public sealed class FfmpegTimeoutException(string message) : Exception(message);

/// <summary>Result of a completed ffmpeg run.</summary>
public sealed record FfmpegRunResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// Own process runner for ffmpeg (deliberately NOT reusing LlmGateway's RunProcessAsync,
/// which is being reworked elsewhere). Supports timeout, external cancellation, and
/// stderr capture; non-zero exit raises <see cref="FfmpegProcessException"/> with the
/// stderr tail (ffmpeg puts its diagnostics on stderr even on progress lines).
/// </summary>
public sealed class FfmpegRunner
{
    public const int StderrTailChars = 4000;

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);

    /// <summary>Runs the given argv (element 0 = executable). Throws on timeout, cancellation, or non-zero exit.</summary>
    public async Task<FfmpegRunResult> RunAsync(
        IReadOnlyList<string> argv,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(argv);
        if (argv.Count == 0)
            throw new ArgumentException("argv must contain at least the executable.", nameof(argv));

        var psi = new ProcessStartInfo
        {
            FileName = argv[0],
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        for (var i = 1; i < argv.Count; i++)
            psi.ArgumentList.Add(argv[i]);

        using var proc = new Process { StartInfo = psi };
        using var timeoutCts = new CancellationTokenSource(timeout ?? DefaultTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var stderr = new StringBuilder();
        var stdout = new StringBuilder();

        proc.Start();
        // ffmpeg waits for stdin only if interactive; closing it prevents a hang.
        proc.StandardInput.Close();

        var stderrTask = Task.Run(() =>
        {
            string? line;
            while ((line = proc.StandardError.ReadLine()) is not null)
            {
                lock (stderr)
                {
                    if (stderr.Length > StderrTailChars * 4) stderr.Clear(); // rolling tail
                    stderr.AppendLine(line);
                }
            }
        }, CancellationToken.None);

        var stdoutTask = Task.Run(() =>
        {
            string? line;
            while ((line = proc.StandardOutput.ReadLine()) is not null)
            {
                lock (stdout) stdout.AppendLine(line);
            }
        }, CancellationToken.None);

        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            await Task.WhenAll(stderrTask, stdoutTask).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException("ffmpeg run was cancelled.", cancellationToken);
            throw new FfmpegTimeoutException(
                $"ffmpeg timed out after {(timeout ?? DefaultTimeout).TotalMinutes:F1} minutes. " +
                $"stderr tail: {Tail(stderr)}");
        }

        await Task.WhenAll(stderrTask, stdoutTask).ConfigureAwait(false);

        if (proc.ExitCode != 0)
            throw new FfmpegProcessException(
                $"ffmpeg exited with code {proc.ExitCode}. stderr tail: {Tail(stderr)}",
                proc.ExitCode,
                Tail(stderr));

        lock (stdout) lock (stderr)
            return new FfmpegRunResult(proc.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited between check and kill.
        }
    }

    private static string Tail(StringBuilder sb)
    {
        lock (sb)
        {
            var s = sb.ToString();
            return s.Length <= StderrTailChars ? s : s[^StderrTailChars..];
        }
    }
}