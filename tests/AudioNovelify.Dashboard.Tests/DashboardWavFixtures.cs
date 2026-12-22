using NAudio.Wave;

namespace AudioNovelify.Dashboard.Tests;

/// <summary>
/// Tiny generated PCM wavs for bulk-QA tests. Same pattern as
/// AudioNovelify.Infrastructure.Tests QaFixtures (24 kHz 16-bit mono).
/// </summary>
internal static class DashboardWavFixtures
{
    public static readonly WaveFormat Format = new(24_000, 16, 1);

    /// <summary>Writes a wav of the given duration; shaped by kind.</summary>
    public static string Write(string dir, string name, DashboardFixtureKind kind, double seconds)
    {
        var path = Path.Combine(dir, name);
        Directory.CreateDirectory(dir);
        var format = Format;
        var totalSamples = (int)(format.SampleRate * seconds);
        using var writer = new WaveFileWriter(path, format);

        var sampleRate = format.SampleRate;
        var phase = 0.0;
        // 173 Hz at 24 kHz peaks under the 0.99 clip floor.
        var step = 2.0 * Math.PI * 173.0 / sampleRate;

        for (var i = 0; i < totalSamples; i++)
        {
            if (kind == DashboardFixtureKind.Silent)
            {
                var remaining = totalSamples - i;
                var block = new byte[remaining * 2];
                writer.Write(block, 0, block.Length);
                return path;
            }

            var value = 0.8 * Math.Sin(phase) + 0.2 * Math.Sin(2 * phase);
            phase += step;
            if (phase > 2 * Math.PI) phase -= 2 * Math.PI;

            if (kind == DashboardFixtureKind.Clipped && i % 4 == 0)
            {
                writer.WriteSample(1.0f);
            }
            else
            {
                writer.WriteSample((float)Math.Clamp(value * 0.5, -0.4, 0.4));
            }
        }

        return path;
    }

    /// <summary>
    /// Text whose CPS lands inside the 5-30 sanity band for a wav of the given
    /// duration (15 CPS target), so duration-vs-text does not add flags.
    /// </summary>
    public static string TextForDuration(double seconds)
    {
        var chars = Math.Max(1, (int)(seconds * 15));
        return new string('a', chars);
    }
}

internal enum DashboardFixtureKind
{
    Normal,
    Silent,
    Clipped,
}