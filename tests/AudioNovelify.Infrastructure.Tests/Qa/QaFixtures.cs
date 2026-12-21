using NAudio.Wave;

namespace AudioNovelify.Infrastructure.Tests.Qa;

/// <summary>Tiny generated PCM wavs for QA tests: silent, clipped, normal (sine tone).</summary>
internal static class QaFixtures
{
    public static readonly WaveFormat Format = new(24_000, 16, 1);

    /// <summary>Writes a wav of the given duration; amplitude/edge-silence shaped by kind.</summary>
    public static string Write(string dir, string name, QaFixtureKind kind, double seconds)
    {
        var path = Path.Combine(dir, name);
        var format = Format;
        var totalSamples = (int)(format.SampleRate * seconds);
        using var writer = new WaveFileWriter(path, format);

        var sampleRate = format.SampleRate;
        var phase = 0.0;
        // 173 Hz at 24 kHz lands its peaks between samples: the highest sample
        // the tone can reach is ~0.49 full scale, under the 0.99 clip floor.
        var step = 2.0 * Math.PI * 173.0 / sampleRate;

        // Silence is written as zero samples; tones sample-by-sample with a
        // smoothed envelope so the peak stays well below the clip floor.
        for (var i = 0; i < totalSamples; i++)
        {
            if (kind == QaFixtureKind.Silent)
            {
                // All-zero wav: write the remainder in zero blocks.
                var remaining = totalSamples - i;
                var block = new byte[remaining * 2];
                writer.Write(block, 0, block.Length);
                return path;
            }

            // Leading/trailing 400 ms of silence, tone in the middle.
            var leadingSamples = (int)(sampleRate * 0.4);
            var trailingSamples = (int)(sampleRate * 0.4);
            if (kind == QaFixtureKind.SilenceAtEdges &&
                (i < leadingSamples || i >= totalSamples - trailingSamples))
            {
                writer.WriteSample(0);
                continue;
            }

            // Smoothed 173 Hz tone at <= 0.4 amplitude. NAudio 3.x WriteSample
            // takes normalized [-1,1] floats, so full scale is 1.0f.
            var value = 0.8 * Math.Sin(phase) + 0.2 * Math.Sin(2 * phase);
            phase += step;
            if (phase > 2 * Math.PI)
                phase -= 2 * Math.PI;

            if (kind == QaFixtureKind.Clipped && i % 4 == 0)
            {
                // Every fourth sample pinned to full scale: isolated hits give
                // no hard run, but the clipped ratio lands near 25%.
                writer.WriteSample(1.0f);
            }
            else
            {
                writer.WriteSample((float)Math.Clamp(value * 0.5, -0.4, 0.4));
            }
        }

        return path;
    }
}

internal enum QaFixtureKind
{
    Normal,
    Silent,
    Clipped,
    SilenceAtEdges,
}
