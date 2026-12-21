using AudioNovelify.Core;
using NAudio.Wave;

namespace AudioNovelify.Infrastructure.Qa;

/// <summary>
/// Per-rendered-wav QA inspector (roadmap M1, qa-accessibility #1/#3):
/// duration-vs-text sanity via <see cref="ChunkSanity"/>, leading/trailing
/// silence detection and full-scale clipping detection, all from one
/// sample-accurate NAudio pass. Pure local analysis: no ffmpeg, no network.
/// </summary>
public sealed class ChunkQaService
{
    /// <summary>A sample is "clipped" at or above this full-scale fraction (16-bit: |sample| >= 32507).</summary>
    public const double ClipThreshold = 0.99;

    /// <summary>Flag when more than this fraction of samples is clipped.</summary>
    public const double ClipRatioLimit = 0.001; // 0.1%

    /// <summary>Hard-fail on any run of this many consecutive clipped samples.</summary>
    public const int ClipRunHardFail = 3;

    /// <summary>Leading/trailing silence beyond this duration is flagged.</summary>
    public const int EdgeSilenceLimitMs = 300;

    /// <summary>Samples below this absolute amplitude count as silence (near-zero full scale).</summary>
    private const double SilenceThreshold = 0.001;

    /// <summary>Sample-accurate read window while scanning for silence/clipping (~1 second).</summary>
    private const int ScanSamplesPerChunk = 48_000;

    /// <summary>
    /// Inspects one rendered wav against its chunk text.
    /// <paramref name="text"/> may be null (only the audio checks then run).
    /// Never throws for unreadable files: returns a verdict with <see cref="QaStatus.Error"/>.
    /// </summary>
    public QaVerdict Inspect(string wavPath, string? text, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wavPath);

        try
        {
            using var reader = new AudioFileReader(wavPath);
            var measuredMs = reader.TotalTime.TotalMilliseconds;

            var flags = new List<string>();
            var sanity = ChunkSanity.Evaluate(text, measuredMs);
            AddSanityFlags(flags, sanity);

            var metrics = ScanSamples(reader.ToSampleProvider(), ct);

            if (metrics.LeadingSilenceMs > EdgeSilenceLimitMs)
                flags.Add($"SilenceAtStart({metrics.LeadingSilenceMs}ms)");
            if (metrics.TrailingSilenceMs > EdgeSilenceLimitMs)
                flags.Add($"SilenceAtEnd({metrics.TrailingSilenceMs}ms)");
            if (metrics.ClippedLongestRun >= ClipRunHardFail)
                flags.Add($"HardClipping(run={metrics.ClippedLongestRun})");
            else if (metrics.ClippedRatio > ClipRatioLimit)
                flags.Add($"Clipping({metrics.ClippedRatio:P2})");

            var status = flags.Count > 0
                ? QaStatus.Flag
                : (measuredMs > 0 ? QaStatus.Ok : QaStatus.Flag);
            if (flags.Count == 0 && measuredMs <= 0)
                flags.Add("EmptyAudio");

            return new QaVerdict(
                status,
                flags,
                measuredMs,
                metrics.LeadingSilenceMs,
                metrics.TrailingSilenceMs,
                metrics.ClippedRatio,
                metrics.ClippedLongestRun);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException
            or ArgumentException or FormatException or UnauthorizedAccessException)
        {
            // A broken/unreadable wav is a finding, not a crash.
            return new QaVerdict(QaStatus.Error, [$"UnreadableWav({ex.GetType().Name})"], 0);
        }
    }

    private static void AddSanityFlags(List<string> flags, ChunkSanityFlag sanity)
    {
        if (sanity.HasFlag(ChunkSanityFlag.EmptyText))
            flags.Add("EmptyText");
        if (sanity.HasFlag(ChunkSanityFlag.EmptyAudio))
            flags.Add("EmptyAudio");
        if (sanity.HasFlag(ChunkSanityFlag.TooShort))
            flags.Add("TooShort");
        if (sanity.HasFlag(ChunkSanityFlag.TooLong))
            flags.Add("TooLong");
    }

    private static WaveScanMetrics ScanSamples(ISampleProvider reader, CancellationToken ct)
    {
        var format = reader.WaveFormat;
        var channels = Math.Max(1, format.Channels);
        if (channels <= 0)
            return new WaveScanMetrics();

        // Scan in 16-bit units, as the qa-accessibility spec defines clipping:
        // a sample is "clipped" at |x| >= 0.99 of the 16-bit full scale
        // (|sample| >= 32507), flagged above 0.1% of samples, hard-fail on any
        // run of >= 3 consecutive clipped samples. Silence: near-zero samples.
        var clipFloor = (short)(ClipThreshold * short.MaxValue); // 32507
        var buffer = new float[ScanSamplesPerChunk];

        long totalSamples = 0, clippedSamples = 0;
        var longestRun = 0;
        var currentRun = 0;
        var seenAudio = false;
        var leadingSilentSamples = 0;
        var trailingSilentSamples = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = ReadFully(reader, buffer);
            if (read == 0)
                break;

            var frames = read / channels;
            for (var i = 0; i < frames; i++)
            {
                // Scan the first channel only; mono wavs (the render target) are exact,
                // and for multi-channel the first channel is representative enough for QA.
                var sample = buffer[i * channels];
                var abs = Math.Abs(sample);
                totalSamples++;

                var isSilent = abs <= SilenceThreshold;
                if (!isSilent)
                {
                    // First audible sample: the leading-silence count stands as
                    // measured; trailing silence restarts from zero.
                    seenAudio = true;
                    trailingSilentSamples = 0;
                }
                else if (!seenAudio)
                {
                    leadingSilentSamples++;
                }
                else
                {
                    // Count trailing silence continuously; a later non-silent
                    // sample resets it, so this only survives at the file end.
                    trailingSilentSamples++;
                }

                // Full-scale test in 16-bit integer units (spec: |x| >= 0.99 FS).
                var abs16 = (int)Math.Round(abs * short.MaxValue);
                if (abs16 >= clipFloor)
                {
                    clippedSamples++;
                    currentRun++;
                    if (currentRun > longestRun)
                        longestRun = currentRun;
                }
                else
                {
                    currentRun = 0;
                }
            }
        }

        var msPerSample = 1_000.0 / format.SampleRate;
        return new WaveScanMetrics
        {
            LeadingSilenceMs = (int)(leadingSilentSamples * msPerSample),
            TrailingSilenceMs = seenAudio ? (int)(trailingSilentSamples * msPerSample) : 0,
            ClippedRatio = totalSamples == 0 ? 0 : (double)clippedSamples / totalSamples,
            ClippedLongestRun = longestRun,
        };
    }

    private static int ReadFully(ISampleProvider provider, float[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = provider.Read(buffer.AsSpan(total, buffer.Length - total));
            if (read <= 0)
                break;
            total += read;
        }

        return total;
    }

    private sealed record WaveScanMetrics
    {
        public int LeadingSilenceMs { get; init; }
        public int TrailingSilenceMs { get; init; }
        public double ClippedRatio { get; init; }
        public long ClippedLongestRun { get; init; }
    }
}
