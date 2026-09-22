using FFMpegCore;

namespace AudioNovelify.Infrastructure;

public static class AudiobookExporter
{
    public static async Task ToM4bAsync(string mergedWav, IReadOnlyList<(string Title, TimeSpan Start)> chapters, string outputM4b)
    {
        var meta = string.Concat(chapters.Select((c, i) =>
            $"[CHAPTER]\nTIMEBASE=1/1000\nSTART={(long)c.Start.TotalMilliseconds}\n" +
            $"END={(i + 1 < chapters.Count ? (long)chapters[i + 1].Start.TotalMilliseconds : 999999999)}\ntitle={c.Title}\n"));
        var metaPath = Path.ChangeExtension(outputM4b, ".ffmeta");
        await File.WriteAllTextAsync(metaPath, ";FFMETADATA1\n" + meta);
        await FFMpegArguments.FromFileInput(mergedWav).AddFileInput(metaPath)
            .OutputToFile(outputM4b, true, o => o.WithAudioCodec("aac")).ProcessAsynchronously();
    }

    public static void WriteAudacityPackage(
        IReadOnlyDictionary<string, string> speakerToWav,
        IReadOnlyList<(string Speaker, int StartMs, string Label)> labels,
        string outputZip)
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var lof = new List<string>();
        foreach (var (speaker, wav) in speakerToWav)
        {
            var name = $"{speaker}.wav".ToLowerInvariant();
            File.Copy(wav, Path.Combine(dir, name));
            lof.Add($"file \"{name}\"");
        }
        File.WriteAllLines(Path.Combine(dir, "project.lof"), lof);
        File.WriteAllLines(Path.Combine(dir, "labels.txt"),
            labels.Select(l => $"{l.StartMs / 1000.0:F3}\t{l.StartMs / 1000.0:F3}\t{l.Speaker}: {l.Label}"));
        if (File.Exists(outputZip))
            File.Delete(outputZip);
        System.IO.Compression.ZipFile.CreateFromDirectory(dir, outputZip);
        Directory.Delete(dir, true);
    }
}
