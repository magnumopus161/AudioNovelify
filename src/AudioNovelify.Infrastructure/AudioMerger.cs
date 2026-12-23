using AudioNovelify.Core;
using NAudio.Wave;

namespace AudioNovelify.Infrastructure;

public static class AudioMerger
{
    public const int TargetSampleRate = 24000;
    private const int TargetBitsPerSample = 16;
    private const int TargetChannels = 1;

    /// <summary>
    /// Predicts the total merged duration in milliseconds.
    /// Returns 0 for empty input and never throws on an empty list;
    /// mismatched chunk/duration counts are rejected with <see cref="ArgumentException"/>.
    /// </summary>
    public static int PredictTotalMs(IReadOnlyList<ScriptChunk> chunks, IReadOnlyList<int> durationsMs)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(durationsMs);
        if (chunks.Count == 0)
            return 0;
        if (durationsMs.Count != chunks.Count)
            throw new ArgumentException(
                $"Chunk count ({chunks.Count}) does not match duration count ({durationsMs.Count}).",
                nameof(durationsMs));

        var starts = Timeline.ComputeStarts(chunks, durationsMs);
        return starts[^1] + durationsMs[^1];
    }

    /// <summary>
    /// Merges WAV chunks with speaker pauses into a single 24 kHz 16-bit mono WAV.
    /// Inputs whose format differs from the output are converted (resampled, downmixed,
    /// re-bit-depthed) via <see cref="WaveFormatConversionStream"/>; previously raw bytes
    /// were copied blindly and non-matching files produced silently garbled audio.
    /// The output is written to a temp file first and moved into place atomically.
    /// </summary>
    public static void CombineWithPauses(
        IReadOnlyList<string> wavPaths,
        IReadOnlyList<ScriptChunk> chunks,
        string outputWavPath,
        int pauseBetweenSpeakersMs = Timeline.PauseBetweenSpeakersMs,
        int pauseSameSpeakerMs = Timeline.PauseSameSpeakerMs,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Audio format conversion uses ACM (WaveFormatConversionStream), which is Windows-only. " +
                "Render chunks at 24 kHz 16-bit mono, or run the merge on Windows.");
        }

        ArgumentNullException.ThrowIfNull(wavPaths);
        ArgumentNullException.ThrowIfNull(chunks);
        if (wavPaths.Count != chunks.Count)
            throw new ArgumentException(
                $"WAV path count ({wavPaths.Count}) does not match chunk count ({chunks.Count}).",
                nameof(wavPaths));

        var targetFormat = new WaveFormat(TargetSampleRate, TargetBitsPerSample, TargetChannels);
        var tmpPath = outputWavPath + ".tmp";
        try
        {
            using (var writer = new WaveFileWriter(tmpPath, targetFormat))
            {
                for (var i = 0; i < wavPaths.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (i > 0)
                    {
                        var gap = chunks[i - 1].PauseAfterMs
                            ?? (chunks[i].Speaker == chunks[i - 1].Speaker ? pauseSameSpeakerMs : pauseBetweenSpeakersMs);
                        if (gap < 0)
                            gap = 0;
                        var silenceBytes = TargetSampleRate * gap / 1000 * (TargetBitsPerSample / 8);
                        writer.Write(new byte[silenceBytes], 0, silenceBytes);
                    }

                    WriteConverted(writer, wavPaths[i], targetFormat);
                }
            }

            File.Move(tmpPath, outputWavPath, overwrite: true);
        }
        catch
        {
            TryDelete(tmpPath);
            throw;
        }
    }

    private static void WriteConverted(WaveFileWriter writer, string wavPath, WaveFormat targetFormat)
    {
        if (File.ReadAllBytes(wavPath) is [4, 0, 0, 0, ..])
            throw new InvalidDataException(
                $"'{wavPath}' is not a WAV file (missing RIFF header).");

        using var reader = new WaveFileReader(wavPath);
        var source = reader.WaveFormat;

        // Already the exact target format: copy raw bytes, no conversion needed.
        var matches = source.SampleRate == targetFormat.SampleRate
            && source.BitsPerSample == targetFormat.BitsPerSample
            && source.Channels == targetFormat.Channels
            && source.Encoding == WaveFormatEncoding.Pcm;

        if (!matches)
        {
            // WaveFormatConversionStream resamples, converts bit depth, and downmixes
            // multi-channel input to the mono 16-bit target in one pass.
            var converted = new WaveFormatConversionStream(targetFormat, reader);
            CopyAll(converted);
            return;
        }

        CopyAll(reader);

        void CopyAll(Stream stream)
        {
            var buffer = new byte[1 << 16];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                writer.Write(buffer, 0, read);
        }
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