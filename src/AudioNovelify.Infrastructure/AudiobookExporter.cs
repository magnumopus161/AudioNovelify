using System.Globalization;
using System.Text;
using FFMpegCore;

namespace AudioNovelify.Infrastructure;

public static class AudiobookExporter
{
    /// <summary>
    /// Exports a merged WAV plus chapter markers to M4B.
    /// Chapters are sorted by start time; END is computed from the next chapter's start
    /// (falling back to the actual merged-file duration for the last chapter, not a
    /// hard-coded sentinel); the FFMETADATA sidecar is written to a temp file and deleted
    /// in a finally block.
    /// </summary>
    public static async Task ToM4bAsync(
        string mergedWav,
        IReadOnlyList<(string Title, TimeSpan Start)> chapters,
        string outputM4b,
        TimeSpan? totalDuration = null,
        CancellationToken cancellationToken = default)
    {
        var ordered = chapters
            .Select((c, i) => (c.Title, c.Start, Index: i))
            .OrderBy(c => c.Start)
            .ThenBy(c => c.Index)
            .ToList();

        var total = totalDuration ?? GetWavDuration(mergedWav);

        var sb = new StringBuilder(";FFMETADATA1\n");
        for (var i = 0; i < ordered.Count; i++)
        {
            var startMs = (long)Math.Round(ordered[i].Start.TotalMilliseconds);
            var endMs = i + 1 < ordered.Count
                ? (long)Math.Round(ordered[i + 1].Start.TotalMilliseconds)
                : (long)Math.Round(total.TotalMilliseconds);
            if (endMs < startMs)
                endMs = startMs;
            sb.Append("[CHAPTER]\n")
              .Append("TIMEBASE=1/1000\n")
              .Append("START=").Append(startMs.ToString(CultureInfo.InvariantCulture)).Append('\n')
              .Append("END=").Append(endMs.ToString(CultureInfo.InvariantCulture)).Append('\n')
              .Append("title=").Append(ordered[i].Title).Append('\n');
        }

        // Temp sidecar next to the output so ffmpeg can read it; always deleted afterwards.
        var metaPath = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(outputM4b)) ?? ".",
            $".ffmeta-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(metaPath, sb.ToString(), cancellationToken);
            await FFMpegArguments.FromFileInput(mergedWav).AddFileInput(metaPath)
                .OutputToFile(outputM4b, true, o => o.WithAudioCodec("aac"))
                .CancellableThrough(cancellationToken).ProcessAsynchronously();
        }
        finally
        {
            TryDelete(metaPath);
        }
    }

    /// <summary>
    /// Computes the duration of a WAV file from its header, or returns <see cref="TimeSpan.Zero"/>
    /// when the file cannot be parsed.
    /// </summary>
    public static TimeSpan GetWavDuration(string wavPath)
    {
        try
        {
            using var fs = File.OpenRead(wavPath);
            using var reader = new BinaryReader(fs);

            if (fs.Length < 12)
                return TimeSpan.Zero;
            var riff = new string(reader.ReadChars(4));
            if (riff != "RIFF")
                return TimeSpan.Zero;
            reader.ReadBytes(4); // size
            var wave = new string(reader.ReadChars(4));
            if (wave != "WAVE")
                return TimeSpan.Zero;

            int? byteRate = null;
            long dataChunkSize = 0;
            while (fs.Position + 8 <= fs.Length)
            {
                var id = new string(reader.ReadChars(4));
                var size = reader.ReadUInt32();
                var chunkStart = fs.Position;
                var bytesToSkip = (long)Math.Min(size, Math.Max(0, fs.Length - chunkStart));

                if (id == "fmt " && size >= 8)
                {
                    fs.Position += 8; // audioFormat + channels
                    byteRate = reader.ReadInt32();
                    fs.Position = chunkStart + bytesToSkip;
                }
                else if (id == "data")
                {
                    dataChunkSize = size;
                    fs.Position = chunkStart + bytesToSkip;
                }
                else
                {
                    fs.Position = chunkStart + bytesToSkip;
                }

                if (size % 2 != 0 && fs.Position < fs.Length)
                    fs.Position += 1; // chunks are word-aligned
                if (byteRate is > 0 && dataChunkSize > 0)
                    break;
            }

            if (byteRate is > 0 && dataChunkSize > 0)
                return TimeSpan.FromSeconds(dataChunkSize / (double)byteRate.Value);
            return TimeSpan.Zero;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException)
        {
            return TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Writes an Audacity project package (per-speaker WAVs, project.lof, labels.txt, zip).
    /// Speaker filenames are sanitized and deduplicated so names differing only by case or
    /// invalid path characters cannot collide or break the file system.
    /// </summary>
    public static void WriteAudacityPackage(
        IReadOnlyDictionary<string, string> speakerToWav,
        IReadOnlyList<(string Speaker, int StartMs, string Label)> labels,
        string outputZip,
        CancellationToken cancellationToken = default)
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var lof = new List<string>();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var speakerToFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (speaker, wav) in speakerToWav)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var baseName = SanitizeFileName(speaker);
                var name = DedupeFileName(baseName, usedNames);
                usedNames.Add(name);
                speakerToFile[speaker] = name;
                File.Copy(wav, Path.Combine(dir, name));
                lof.Add($"file \"{name}\"");
            }

            File.WriteAllLines(Path.Combine(dir, "project.lof"), lof);

            // Labels: end time is the start of the next label so rows are never zero-length.
            var orderedLabels = labels
                .Select((l, i) => (l.Speaker, l.StartMs, l.Label, Index: i))
                .OrderBy(l => l.StartMs)
                .ThenBy(l => l.Index)
                .ToList();

            var labelLines = new List<string>(orderedLabels.Count);
            for (var i = 0; i < orderedLabels.Count; i++)
            {
                var l = orderedLabels[i];
                var endMs = i + 1 < orderedLabels.Count ? orderedLabels[i + 1].StartMs : l.StartMs;
                if (endMs <= l.StartMs)
                    endMs = l.StartMs;
                speakerToFile.TryGetValue(l.Speaker ?? "", out var file);
                var speakerOut = string.IsNullOrWhiteSpace(file) ? (l.Speaker ?? "NARRATOR") : file;
                labelLines.Add(
                    $"{l.StartMs / 1000.0:F3}\t{endMs / 1000.0:F3}\t{speakerOut}: {l.Label}");
            }

            File.WriteAllLines(Path.Combine(dir, "labels.txt"), labelLines);

            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(outputZip))
                File.Delete(outputZip);
            System.IO.Compression.ZipFile.CreateFromDirectory(dir, outputZip);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' or ' ' || ch > 127
                ? ch
                : '_');
        }

        var sanitized = sb.ToString().Trim().TrimEnd('.');
        return sanitized.Length == 0 ? "speaker" : sanitized;
    }

    private static string DedupeFileName(string baseName, HashSet<string> usedNames)
    {
        var candidate = baseName + ".wav";
        var counter = 2;
        while (!usedNames.Add(candidate))
        {
            candidate = $"{baseName}_{counter}.wav";
            counter++;
        }

        return candidate;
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