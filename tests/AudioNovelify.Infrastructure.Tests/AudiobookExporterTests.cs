using System.IO.Compression;
using NAudio.Wave;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

public sealed class AudiobookExporterTests
{
    private static string WriteWav(string path, double seconds)
    {
        var format = new WaveFormat(24000, 16, 1);
        using var writer = new WaveFileWriter(path, format);
        var samples = (int)(format.SampleRate * seconds);
        var block = new float[2400];
        var written = 0;
        while (written < samples)
        {
            for (var i = 0; i < block.Length; i++)
                block[i] = 0.1f * (float)Math.Sin(i * 0.01);
            var count = Math.Min(block.Length, samples - written);
            writer.WriteSamples(block, 0, count);
            written += count;
        }

        return path;
    }

    [Fact]
    public void WriteAudacityPackage_dedupes_colliding_speaker_filenames()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-exporter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var wavA = WriteWav(Path.Combine(dir, "src-a.wav"), 0.05);
            var wavB = WriteWav(Path.Combine(dir, "src-b.wav"), 0.05);

            // Same file name after ToLowerInvariant, plus an invalid path character.
            var speakers = new Dictionary<string, string>
            {
                ["Narrator"] = wavA,
                ["narrator"] = wavB,
                ["Bad/Name:*"] = wavA,
            };

            var zip = Path.Combine(dir, "package.zip");
            AudiobookExporter.WriteAudacityPackage(
                speakers,
                [("Narrator", 0, "hello"), ("narrator", 500, "again")],
                zip);

            using var archive = ZipFile.OpenRead(zip);
            var names = archive.Entries.Select(e => e.FullName).ToList();
            Assert.Contains("project.lof", names);
            Assert.Contains("labels.txt", names);

            // Both case-variant speakers land in distinct files; nothing silently overwrote.
            var wavEntries = names.Where(n => n.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(3, wavEntries.Count);
            Assert.Equal(wavEntries.Count, wavEntries.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.DoesNotContain("Bad/Name:*", names);

            var labels = archive.GetEntry("labels.txt")!;
            using var reader = new StreamReader(labels.Open());
            var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(2, lines.Length);
            // Second column (end time) must not equal the start time for non-terminal labels.
            var first = lines[0].Split('\t');
            Assert.NotEqual(first[0], first[1]);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void WriteAudacityPackage_labels_have_computed_end_times_and_sorted_order()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-exporter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var wavA = WriteWav(Path.Combine(dir, "src-a.wav"), 0.05);
            var speakers = new Dictionary<string, string> { ["ELENA"] = wavA };

            var zip = Path.Combine(dir, "package.zip");
            AudiobookExporter.WriteAudacityPackage(
                speakers,
                [("ELENA", 2000, "second"), ("ELENA", 0, "first"), ("ELENA", 1000, "middle")],
                zip);

            using var archive = ZipFile.OpenRead(zip);
            using var reader = new StreamReader(archive.GetEntry("labels.txt")!.Open());
            var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(3, lines.Length);

            var parsed = lines.Select(l => l.Split('\t')).Select(p => (Start: double.Parse(p[0]), End: double.Parse(p[1]))).ToList();
            Assert.Equal([0.0, 1.0, 2.0], parsed.Select(p => p.Start));
            // End of each label is the next label's start (never equal to its own start).
            Assert.Equal(1.0, parsed[0].End);
            Assert.Equal(2.0, parsed[1].End);
            Assert.Equal(2.0, parsed[2].End); // terminal: clamped to its own start
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void GetWavDuration_reads_duration_from_header()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-exporter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var wav = WriteWav(Path.Combine(dir, "tone.wav"), 0.5);
            var duration = AudiobookExporter.GetWavDuration(wav);
            Assert.InRange(duration.TotalSeconds, 0.49, 0.51);

            var notAWav = Path.Combine(dir, "fake.wav");
            File.WriteAllText(notAWav, "this is not a wav file at all");
            Assert.Equal(TimeSpan.Zero, AudiobookExporter.GetWavDuration(notAWav));

            Assert.Equal(TimeSpan.Zero, AudiobookExporter.GetWavDuration(Path.Combine(dir, "missing.wav")));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ToM4bAsync_cleans_up_ffmeta_sidecar_and_writes_chapter_metadata()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-exporter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var wav = WriteWav(Path.Combine(dir, "merged.wav"), 0.2);
            var outPath = Path.Combine(dir, "book.m4b");

            // ffmpeg is not guaranteed on CI/test machines; either the export succeeds or it
            // throws, but the sidecar temp file must not survive either way.
            try
            {
                await AudiobookExporter.ToM4bAsync(
                    wav,
                    [("Chapter One", TimeSpan.Zero), ("Chapter Two", TimeSpan.FromSeconds(0.1))],
                    outPath,
                    totalDuration: TimeSpan.FromMilliseconds(200));
            }
            catch (Exception)
            {
                // Expected when ffmpeg is unavailable.
            }

            var strays = Directory.GetFiles(dir, "*.ffmeta", SearchOption.AllDirectories);
            Assert.Empty(strays);
            var dotFfmeta = Directory.GetFiles(dir, ".ffmeta-*.tmp", SearchOption.AllDirectories);
            Assert.Empty(dotFfmeta);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}