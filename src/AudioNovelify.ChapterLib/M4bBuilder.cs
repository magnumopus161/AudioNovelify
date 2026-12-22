using System.Globalization;
using AudioNovelify.Core;

namespace AudioNovelify.ChapterLib;

/// <summary>Outcome of one M4bBuilder run.</summary>
/// <param name="Succeeded">True when the M4B file was written.</param>
/// <param name="Skipped">
/// True when the run was skipped gracefully (missing ffmpeg executable, or the
/// caller-supplied loudness measurement was unavailable). Never true together with
/// <see cref="Succeeded"/>.
/// </param>
/// <param name="Reason">Human-readable skip/failure reason; null on success.</param>
/// <param name="OutputPath">The M4B path when written; null otherwise.</param>
public sealed record M4bBuildResult(
    bool Succeeded,
    bool Skipped,
    string? Reason,
    string? OutputPath)
{
    public static M4bBuildResult Success(string outputPath) => new(true, false, null, outputPath);
    public static M4bBuildResult Skip(string reason) => new(false, true, reason, null);
    public static M4bBuildResult Fail(string reason) => new(false, false, reason, null);
}

/// <summary>
/// Builds a chaptered M4B from the merged WAV: writes an FFMETADATA1 sidecar
/// (book tags + chapter blocks), then invokes ffmpeg for a pinned AAC 64 kbps /
/// 44.1 kHz delivery encode with metadata attachment. Standalone: no FFMpegCore,
/// no LlmGateway; process launching goes through <see cref="IFfmpegRunner"/>.
/// </summary>
public sealed class M4bBuilder
{
    /// <summary>Delivery bitrate, pinned per the audiobook convention.</summary>
    public const int BitrateKbps = 64;

    /// <summary>Delivery sample rate, pinned.</summary>
    public const int SampleRateHz = 44100;

    private readonly IFfmpegRunner _runner;

    public M4bBuilder(IFfmpegRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _runner = runner;
    }

    /// <summary>
    /// Builds the M4B at <paramref name="outputM4b"/>.
    /// </summary>
    /// <param name="ffmpegPath">ffmpeg executable path or name on PATH.</param>
    /// <param name="mergedWav">Merged master WAV (delivery sample rate is converted here).</param>
    /// <param name="metadata">Book-level tags.</param>
    /// <param name="chapters">Chapter markers; sorted internally.</param>
    /// <param name="totalDurationMs">Master duration; clamps the last chapter's END.</param>
    /// <param name="outputM4b">Destination M4B path (sidecar is written next to it).</param>
    /// <param name="loudness">
    /// Optional measured loudness of <paramref name="mergedWav"/>. When provided, the
    /// encode applies a linear-safe loudnorm pass to Core's
    /// <see cref="LoudnessTarget.Audiobook"/> profile; when null, no filter is applied.
    /// </param>
    public async Task<M4bBuildResult> BuildAsync(
        string ffmpegPath,
        string mergedWav,
        string outputM4b,
        AudiobookMetadata metadata,
        IReadOnlyList<ChapterMarker> chapters,
        long totalDurationMs,
        LoudnessMeasurement? loudness = null,
        IReadOnlyList<ChapterImage>? images = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(mergedWav);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputM4b);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(chapters);
        if (chapters.Count == 0)
            return M4bBuildResult.Fail("No chapter markers; nothing to encode.");

        // Sidecar next to the output so ffmpeg can read it; always deleted afterwards
        // (same lifecycle convention as Infrastructure's AudiobookExporter).
        var sidecarPath = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(outputM4b)) ?? ".",
            $".ffmeta-{Guid.NewGuid():N}.tmp");

        FfmpegResult result;
        try
        {
            await File.WriteAllTextAsync(sidecarPath,
                FfmpegMetadataWriter.Build(metadata, chapters, totalDurationMs), ct).ConfigureAwait(false);

            // Skip images whose file vanished between resolve and encode (graceful).
            var usableImages = images is null
                ? null
                : images.Where(im => File.Exists(im.ImagePath)).ToList();

            var argv = BuildEncodeArgs(ffmpegPath, mergedWav, sidecarPath, loudness, null, usableImages);
            result = await _runner.RunAsync(argv, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return M4bBuildResult.Skip("ffmpeg not found; M4B export skipped. " + ex.Message);
        }
        finally
        {
            TryDelete(sidecarPath);
        }

        if (result.ExitCode == -1 && result.StdErrTail.StartsWith("ffmpeg could not be started", StringComparison.Ordinal))
            return M4bBuildResult.Skip(result.StdErrTail);

        if (result.ExitCode != 0)
            return M4bBuildResult.Fail(
                $"ffmpeg exited with code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}. " +
                result.StdErrTail);

        return M4bBuildResult.Success(Path.GetFullPath(outputM4b));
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
            // Best-effort cleanup; the original outcome is what matters.
        }
    }

    /// <summary>
    /// Pure argv builder (testable without a process): the ffmpeg encode line for the
    /// M4B. Two inputs: the WAV, then the metadata sidecar mapped as metadata; AAC
    /// pinned 64 kbps 44.1 kHz stereo; optional linear-safe loudnorm from Core.
    /// The sidecar must already exist on disk (BuildAsync writes and cleans it up).
    /// When <paramref name="images"/> is provided, each image becomes an extra input
    /// after the sidecar and is attached as chapter cover art via per-stream
    /// <c>-disposition:N attached_pic</c> (input indices: 0 = wav, 1 = sidecar,
    /// images start at 2).
    /// </summary>
    public static IReadOnlyList<string> BuildEncodeArgs(
        string ffmpegPath,
        string mergedWav,
        string metadataSidecarPath,
        LoudnessMeasurement? loudness = null,
        LoudnessTarget? target = null,
        IReadOnlyList<ChapterImage>? images = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(mergedWav);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataSidecarPath);
        var t = target ?? LoudnessTarget.Audiobook;

        var args = new List<string>
        {
            ffmpegPath,
            "-hide_banner",
            "-nostdin",
            "-y",
            "-i", mergedWav,
            "-i", metadataSidecarPath,
        };

        // Chapter images (attached pictures): one extra input each, after the sidecar.
        if (images is { Count: > 0 })
        {
            foreach (var image in images)
            {
                ArgumentNullException.ThrowIfNull(image);
                ArgumentException.ThrowIfNullOrWhiteSpace(image.ImagePath);
                args.Add("-i");
                args.Add(image.ImagePath);
            }
        }

        args.Add("-map");
        args.Add("0:a");
        args.Add("-map_metadata");
        args.Add("1");
        args.Add("-map_chapters");
        args.Add("1");

        for (var i = 0; i < images?.Count; i++)
        {
            var inputIndex = (2 + i).ToString(CultureInfo.InvariantCulture);
            args.Add("-map");
            args.Add(inputIndex + ":v");
            args.Add("-disposition:" + inputIndex);
            args.Add("attached_pic");
        }

        if (loudness is not null)
        {
            if (!loudness.IsValid)
                throw new ArgumentException("Invalid loudness measurement.", nameof(loudness));
            if (!t.IsValid)
                throw new ArgumentException("Invalid loudness target.", nameof(target));
            args.Add("-af");
            args.Add(LoudnessNormalizer.BuildFilterString(t, loudness));
        }

        args.AddRange(
        [
            "-c:a", "aac",
            "-b:a", BitrateKbps.ToString(CultureInfo.InvariantCulture) + "k",
            "-ar", SampleRateHz.ToString(CultureInfo.InvariantCulture),
            "-ac", "2",
        ]);

        return args;
    }
}