using NAudio.Wave;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// Synthetic wav fixtures for E2E tests: no external services, no network,
/// deterministic samples. Used to simulate TTS output and to feed QA/mixer.
/// </summary>
internal static class SyntheticAudio
{
    /// <summary>24 kHz mono 16-bit, matching the render target format.</summary>
    public static readonly WaveFormat Format24kMono = new(24_000, 16, 1);

    /// <summary>
    /// Writes a speech-like wav: a smoothed low-amplitude tone whose length
    /// matches the chunk text at a realistic pace (14 chars/sec), so
    /// <c>ChunkQaService</c> duration-vs-text sanity passes cleanly.
    /// Peak stays well under the 0.99 clip floor.
    /// </summary>
    public static string WriteSpeechLikeWav(string dir, string name, string text)
    {
        var seconds = Math.Clamp(text.Length / 14.0, 0.8, 30.0);
        return WriteTone(dir, name, seconds);
    }

    /// <summary>Writes a sine-tone wav of the given duration at &lt;= 0.4 amplitude.</summary>
    public static string WriteTone(string dir, string name, double seconds, int frequencyHz = 173)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        var totalSamples = (int)(Format24kMono.SampleRate * seconds);
        using var writer = new WaveFileWriter(path, Format24kMono);

        var phase = 0.0;
        var step = 2.0 * Math.PI * frequencyHz / Format24kMono.SampleRate;
        for (var i = 0; i < totalSamples; i++)
        {
            var value = 0.3 * Math.Sin(phase) + 0.1 * Math.Sin(2 * phase);
            phase += step;
            if (phase > 2 * Math.PI) phase -= 2 * Math.PI;
            writer.WriteSample((float)value);
        }
        return path;
    }

    /// <summary>
    /// Writes a wav with 500 ms of silence at both edges and a tone in the
    /// middle: ChunkQaService must flag SilenceAtStart and SilenceAtEnd.
    /// </summary>
    public static string WriteWavWithEdgeSilence(string dir, string name)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        var edgeSamples = (int)(Format24kMono.SampleRate * 0.5);
        var bodySamples = (int)(Format24kMono.SampleRate * 1.2);
        using var writer = new WaveFileWriter(path, Format24kMono);

        writer.Write(new byte[edgeSamples * 2], 0, edgeSamples * 2);

        var phase = 0.0;
        var step = 2.0 * Math.PI * 173 / Format24kMono.SampleRate;
        for (var i = 0; i < bodySamples; i++)
        {
            var value = 0.3 * Math.Sin(phase);
            phase += step;
            if (phase > 2 * Math.PI) phase -= 2 * Math.PI;
            writer.WriteSample((float)value);
        }

        writer.Write(new byte[edgeSamples * 2], 0, edgeSamples * 2);
        return path;
    }

    /// <summary>Writes an all-silence wav (QA: EmptyAudio/EmptyText territory).</summary>
    public static string WriteSilentWav(string dir, string name, double seconds = 1.0)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        var totalSamples = (int)(Format24kMono.SampleRate * seconds);
        using var writer = new WaveFileWriter(path, Format24kMono);
        var block = new byte[totalSamples * 2];
        writer.Write(block, 0, block.Length);
        return path;
    }
}