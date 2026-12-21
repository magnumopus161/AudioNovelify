using System.Diagnostics;
using AudioNovelify.Core;

namespace AudioNovelify.Infrastructure.Qa;

/// <summary>
/// Per-chunk loudness normalization to a <see cref="LoudnessTarget"/> via
/// ffmpeg two-pass loudnorm (roadmap M1, qa-accessibility #2). Writes a
/// <c>*.norm.wav</c> sidecar next to the raw take; the raw take is never
/// modified. Never crashes on a missing ffmpeg: returns a
/// <see cref="QaStatus.Skipped"/> verdict instead.
/// </summary>
public sealed class LoudnessNormalizer
{
    /// <summary>Process timeout for one ffmpeg pass (generous for tiny chunk wavs).</summary>
    private static readonly TimeSpan PassTimeout = TimeSpan.FromMinutes(5);

    private readonly IFfmpegLocator _locator;

    public LoudnessNormalizer(IFfmpegLocator? locator = null)
    {
        _locator = locator ?? new PathFfmpegLocator();
    }

    /// <summary>
    /// Normalizes <paramref name="inputWavPath"/> to <paramref name="outputWavPath"/>
    /// (convention: <c>chunk_&lt;id&gt;.norm.wav</c> beside the raw take) using the
    /// audiobook profile (-18 LUFS) by default. Atomic: output is written to a
    /// temp path then moved into place.
    /// </summary>
    public async Task<QaVerdict> NormalizeAsync(
        string inputWavPath,
        string outputWavPath,
        LoudnessTarget? target = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputWavPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputWavPath);
        if (!File.Exists(inputWavPath))
            throw new FileNotFoundException("Input wav not found.", inputWavPath);

        target ??= LoudnessTarget.Audiobook;

        var ffmpeg = _locator.FindFfmpeg();
        if (string.IsNullOrEmpty(ffmpeg))
        {
            // Degrade, never crash: QA can still flag; normalization is simply unavailable.
            return new QaVerdict(QaStatus.Skipped, ["SkippedNoFfmpeg"], 0);
        }

        // Pass 1: measure.
        var measurePsi = LoudnormCommandBuilder.BuildMeasurePass(ffmpeg, inputWavPath, target);
        var (measureExit, measureStderr) = await RunAsync(measurePsi, ct).ConfigureAwait(false);
        if (measureExit != 0)
            return new QaVerdict(QaStatus.Error, [$"MeasureFailed(exit={measureExit})"], 0);

        LoudnormMeasureResult measured;
        try
        {
            measured = LoudnormCommandBuilder.ParseMeasurement(measureStderr);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException)
        {
            return new QaVerdict(QaStatus.Error, [$"MeasureParseFailed({ex.GetType().Name})"], 0);
        }

        var measurement = new LoudnessMeasurement(measured.InputI, measured.InputTp, measured.InputLra);

        // Pass 2: apply, atomically (tmp file then move).
        var tmpPath = outputWavPath + ".tmp";
        try
        {
            var applyPsi = LoudnormCommandBuilder.BuildApplyPass(
                ffmpeg, inputWavPath, tmpPath, target, measurement);
            var (applyExit, _) = await RunAsync(applyPsi, ct).ConfigureAwait(false);
            if (applyExit != 0)
                return new QaVerdict(QaStatus.Error, [$"ApplyFailed(exit={applyExit})"], 0);

            File.Move(tmpPath, outputWavPath, overwrite: true);
        }
        catch
        {
            TryDelete(tmpPath);
            throw;
        }

        return new QaVerdict(QaStatus.Ok, [], 0);
    }

    private static async Task<(int ExitCode, string StdErr)> RunAsync(
        ProcessStartInfo psi, CancellationToken ct)
    {
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ffmpeg process.");

        // Drain both pipes concurrently so ffmpeg never blocks on a full buffer.
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(PassTimeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            return (-1, "ffmpeg pass timed out");
        }

        var stderr = await stderrTask.ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);
        return (process.ExitCode, stderr);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup; the original exception is what matters.
        }
    }
}
