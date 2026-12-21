using AudioNovelify.Core;
using NAudio.Wave;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

public sealed class MergerTests
{
    private static string WriteWav(string path, WaveFormat format, double seconds, double frequency = 440)
    {
        var samples = (int)(format.SampleRate * seconds);
        using var writer = new WaveFileWriter(path, format);
        var block = new float[format.Channels * 4800];
        var samplesPerBlock = Math.Max(1, format.SampleRate / 10); // ~100 ms blocks
        var written = 0;
        var phase = 0.0;
        var step = 2.0 * Math.PI * frequency / format.SampleRate;
        while (written < samples)
        {
            for (var i = 0; i < block.Length; i++)
            {
                block[i] = (float)Math.Sin(phase);
                phase += step;
                if (phase > 2 * Math.PI)
                    phase -= 2 * Math.PI;
            }

            var count = Math.Min(samplesPerBlock, samples - written);
            writer.WriteSamples(block, 0, count * format.Channels);
            written += count;
        }

        return path;
    }

    private static ScriptChunk Chunk(int id, string speaker, int? pauseAfterMs = null) =>
        new(id, speaker, "text", "neutral", 0.5, "Calm.", "pending", pauseAfterMs);

    [Fact]
    public void Total_matches_timeline_math()
    {
        var chunks = new[]
        {
            new ScriptChunk(0, "A", "a", "neutral", 0.1, "Calm.", "done"),
            new ScriptChunk(1, "B", "b", "fear", 0.8, "Gasp.", "done"),
        };
        var total = AudioMerger.PredictTotalMs(chunks, new[] { 1000, 2000 });
        Assert.Equal(3500, total);
    }

    [Fact]
    public void PredictTotalMs_returns_zero_for_empty_input()
    {
        Assert.Equal(0, AudioMerger.PredictTotalMs([], []));
    }

    [Fact]
    public void PredictTotalMs_rejects_mismatched_counts()
    {
        var chunks = new[] { Chunk(0, "A") };
        Assert.Throws<ArgumentException>(() => AudioMerger.PredictTotalMs(chunks, [1000, 2000]));
    }

    [Fact]
    public void CombineWithPauses_writes_24k_mono_output_and_no_temp_file()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-merger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var format = new WaveFormat(24000, 16, 1);
            var a = WriteWav(Path.Combine(dir, "a.wav"), format, 0.2);
            var b = WriteWav(Path.Combine(dir, "b.wav"), format, 0.2);
            var output = Path.Combine(dir, "merged.wav");

            AudioMerger.CombineWithPauses([a, b], [Chunk(0, "A"), Chunk(1, "B")], output);

            Assert.True(File.Exists(output));
            Assert.False(File.Exists(output + ".tmp"));
            using var reader = new WaveFileReader(output);
            Assert.Equal(24000, reader.WaveFormat.SampleRate);
            Assert.Equal(16, reader.WaveFormat.BitsPerSample);
            Assert.Equal(1, reader.WaveFormat.Channels);
            // 0.2s + 0.2s audio + 500ms speaker-change pause, all at 24 kHz.
            var expectedSamples = (int)(24000 * 0.2) * 2 + 24000 * 500 / 1000;
            Assert.Equal((long)expectedSamples * 2, reader.Length);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void CombineWithPauses_converts_input_at_different_sample_rate_and_channel_count()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-merger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 48 kHz stereo 16-bit input: raw byte concatenation would garble this.
            var stereo = new WaveFormat(48000, 16, 2);
            var a = WriteWav(Path.Combine(dir, "stereo.wav"), stereo, 0.25);
            var mono = WriteWav(Path.Combine(dir, "mono.wav"), new WaveFormat(24000, 16, 1), 0.25);
            var output = Path.Combine(dir, "merged.wav");

            AudioMerger.CombineWithPauses(
                [a, mono],
                [Chunk(0, "A"), Chunk(1, "A")],
                output);

            using var reader = new WaveFileReader(output);
            Assert.Equal(24000, reader.WaveFormat.SampleRate);
            Assert.Equal(16, reader.WaveFormat.BitsPerSample);
            Assert.Equal(1, reader.WaveFormat.Channels);

            // 0.25s + 0.25s audio + 250ms same-speaker pause, resampled to the target rate.
            var expectedSamples = 24000 / 4 * 2 + 24000 * 250 / 1000;
            Assert.True(Math.Abs(reader.Length / 2 - expectedSamples) <= 480,
                $"sample count {reader.Length / 2} deviates from expected {expectedSamples}");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void CombineWithPauses_overwrites_existing_output_atomically()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-merger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var format = new WaveFormat(24000, 16, 1);
            var a = WriteWav(Path.Combine(dir, "a.wav"), format, 0.1);
            var output = Path.Combine(dir, "merged.wav");
            File.WriteAllText(output, "stale");

            AudioMerger.CombineWithPauses([a], [Chunk(0, "A")], output);

            using var reader = new WaveFileReader(output);
            Assert.Equal(24000, reader.WaveFormat.SampleRate);
            Assert.True(reader.Length > 0);
            Assert.False(File.Exists(output + ".tmp"));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void CombineWithPauses_rejects_mismatched_chunk_and_path_counts()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-merger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var format = new WaveFormat(24000, 16, 1);
            var a = WriteWav(Path.Combine(dir, "a.wav"), format, 0.05);
            var output = Path.Combine(dir, "merged.wav");

            Assert.Throws<ArgumentException>(
                () => AudioMerger.CombineWithPauses([a], [Chunk(0, "A"), Chunk(1, "B")], output));
            Assert.False(File.Exists(output));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}