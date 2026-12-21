using NAudio.Wave;

namespace AudioNovelify.SoundStage;

/// <summary>
/// Tiny synthetic WAV generator for tests and library placeholders.
/// Writes 16-bit PCM at the requested format; no external assets needed.
/// </summary>
public static class ToneGenerator
{
    /// <summary>
    /// Writes a sine (or silence at amplitude 0) wav file.
    /// </summary>
    public static void WriteSineWave(
        string path,
        WaveFormat format,
        int durationMs,
        double frequencyHz = 440.0,
        double amplitude = 0.5)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(format);
        if (format.Encoding != WaveFormatEncoding.Pcm && format.BitsPerSample != 16)
            throw new ArgumentException("ToneGenerator writes 16-bit PCM only.", nameof(format));
        if (durationMs < 0)
            throw new ArgumentOutOfRangeException(nameof(durationMs));

        var channels = Math.Max(1, format.Channels);
        var sampleRate = format.SampleRate;
        var totalSamples = (int)((long)durationMs * sampleRate / 1000.0);
        var bytes = new byte[totalSamples * channels * 2];

        var offset = 0;
        for (var i = 0; i < totalSamples; i++)
        {
            var sample = (short)(Math.Sin(2.0 * Math.PI * frequencyHz * i / sampleRate) * amplitude * short.MaxValue);
            for (var c = 0; c < channels; c++)
            {
                bytes[offset++] = (byte)(sample & 0xFF);
                bytes[offset++] = (byte)((sample >> 8) & 0xFF);
            }
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        using var writer = new WaveFileWriter(path, format);
        writer.Write(bytes, 0, bytes.Length);
    }

    /// <summary>24 kHz mono 16-bit silence — the standard voice format.</summary>
    public static void WriteSilence(string path, int durationMs, int sampleRate = 24000, int channels = 1) =>
        WriteSineWave(path, new WaveFormat(sampleRate, 16, channels), durationMs, amplitude: 0.0);
}