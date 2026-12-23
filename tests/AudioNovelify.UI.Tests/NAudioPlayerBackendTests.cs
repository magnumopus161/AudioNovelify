using AudioNovelify.Uno.Services;
using NAudio.Wave;
using Xunit;

namespace AudioNovelify.UI.Tests;

/// <summary>Real NAudio backend against the 16-bit mono PCM that TTS providers return.</summary>
public class NAudioPlayerBackendTests
{
    [Fact]
    public void Plays_pcm16_wav_and_reports_position_in_milliseconds()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pcm16-{Guid.NewGuid():N}.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(24_000, 16, 1)))
            writer.Write(new byte[48_000], 0, 48_000);

        try
        {
            using var backend = new NAudioPlayerBackend();
            backend.Open(path);
            Assert.Equal(1000, backend.DurationMs);

            backend.Seek(500);
            Assert.Equal(500, backend.PositionMs);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
