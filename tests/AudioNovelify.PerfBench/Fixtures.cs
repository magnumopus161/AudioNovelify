using System.Text;
using AudioNovelify.Core;

namespace AudioNovelify.PerfBench;

/// <summary>Deterministic synthetic fixtures shared by all benchmark groups.</summary>
public static class Fixtures
{
    /// <summary>Root for all bench scratch data (wavs, sqlite files). Cleaned by caller.</summary>
    public static string ScratchRoot { get; private set; } = "";

    public static void InitScratch()
    {
        ScratchRoot = Path.Combine(Path.GetTempPath(), "an-perfbench-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(ScratchRoot);
    }

    public static void CleanupScratch()
    {
        try
        {
            if (ScratchRoot.Length > 0 && Directory.Exists(ScratchRoot))
                Directory.Delete(ScratchRoot, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private static Random Rng() => new(20261222);

    private static readonly string[] NounPool =
    [
        "Lan", "Minh", "Hương", "Tuấn", "cô gái", "người đàn ông", "ngôi nhà cũ",
        "con đường nhỏ", "kỷ niệm", "bóng tối", "ánh trăng", "gió chiều",
    ];

    private static readonly string[] VerbPool =
        ["bước", "nhìn", "nói", "nghĩ", "cười", "khóc", "chạy", "nghe", "thấy", "biết"];

    private static readonly string[] ObjectPool =
        ["cánh đồng", "tờ giấy cũ", "chiếc lá", "giọt mưa", "ánh mắt", "ngôi sao",
         "tấm ảnh", "con đường", "bãi biển", "kỷ vật"];

    private static readonly string[] AdjectivePool =
        ["xanh", "cũ kỹ", "lặng lẽ", "nóng bức", "buồn bã", "rực rỡ", "im lìm", "dài lâu"];

    /// <summary>
    /// ~targetChars of plausible Vietnamese novel prose: chapter headers (Vietnamese),
    /// paragraphs, quoted dialogue with speaker tags, punctuation variety. Deterministic.
    /// </summary>
    public static string VietnameseNovel(int targetChars = 100_000)
    {
        var rng = Rng();
        var sb = new StringBuilder(targetChars + 4096);
        var chapter = 1;
        var paragraphs = 0;

        while (sb.Length < targetChars)
        {
            if (chapter % 5 == 1)
            {
                sb.Append("Chương ").Append(chapter).AppendLine();
                sb.AppendLine();
            }

            for (var p = 0; p < 6 && sb.Length < targetChars; p++)
            {
                var verb = VerbPool[rng.Next(VerbPool.Length)];
                var adj = AdjectivePool[rng.Next(AdjectivePool.Length)];

                var kind = rng.Next(10);
                if (kind < 3)
                {
                    // Dialogue with tag
                    var speaker = NounPool[rng.Next(NounPool.Length)];
                    sb.Append('"').Append(Sentence(rng))
                      .Append(rng.Next(4) == 0 ? "..." : ".").AppendLine("\"")
                      .Append(speaker).Append(" ").Append(verb)
                      .Append(rng.Next(2) == 0 ? ", giọng " + adj + "." : ".")
                      .AppendLine();
                }
                else if (kind < 4)
                {
                    // Thought
                    sb.Append('(').Append(NounPool[rng.Next(NounPool.Length)]).Append(" thầm nghĩ: ")
                      .Append(Sentence(rng)).AppendLine("...)");
                }
                else
                {
                    sb.AppendLine(Sentence(rng));
                }

                paragraphs++;
                if (paragraphs % 7 == 0)
                    sb.AppendLine(); // paragraph break inside a chapter
            }

            chapter++;
        }

        // Trim to target on a line boundary.
        var s = sb.ToString();
        if (s.Length > targetChars)
        {
            var cut = s.LastIndexOf('\n', Math.Min(targetChars, s.Length - 1));
            if (cut > 0) s = s[..cut];
        }
        return s;
    }

    private static string Sentence(Random rng)
    {
        var parts = new List<string>();
        var clauses = rng.Next(2, 5);
        for (var i = 0; i < clauses; i++)
        {
            var clause = $"{NounPool[rng.Next(NounPool.Length)]} {VerbPool[rng.Next(VerbPool.Length)]} {ObjectPool[rng.Next(ObjectPool.Length)]}";
            if (rng.Next(3) == 0)
                clause += " " + AdjectivePool[rng.Next(AdjectivePool.Length)];
            parts.Add(clause);
        }
        var text = string.Join(rng.Next(2) == 0 ? ", " : "; ", parts);
        return char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }

    /// <summary>Script lines (~60-200 chars) drawn from the novel, for pauser/parser loops.</summary>
    public static string[] ScriptLines(int count)
    {
        var novel = VietnameseNovel(20_000);
        var lines = novel.Replace("\r\n", "\n").Split('\n')
            .Where(l => l.Trim().Length > 0)
            .ToList();

        var rng = Rng();
        var result = new string[count];
        for (var i = 0; i < count; i++)
            result[i] = lines.Count > 0 ? lines[rng.Next(lines.Count)] : "Một câu ngắn.";
        return result;
    }

    /// <summary>Deterministic ScriptChunks cycling through the emotion taxonomy and speaker set.</summary>
    public static IReadOnlyList<ScriptChunk> Chunks(int count, string[]? texts = null)
    {
        var rng = Rng();
        var speakers = new[] { "NARRATOR", "Lan", "Minh", "Hương", "Tuấn" };
        texts ??= ScriptLines(Math.Min(count, 2000));
        var chunks = new ScriptChunk[count];
        for (var i = 0; i < count; i++)
        {
            chunks[i] = new ScriptChunk(
                i + 1,
                speakers[rng.Next(speakers.Length)],
                texts[i % texts.Length],
                Emotion.All[rng.Next(Emotion.All.Count)],
                Math.Round(rng.NextDouble(), 2),
                string.Empty,
                "pending",
                rng.Next(4) == 0 ? 250 + rng.Next(10) * 50 : null);
        }
        return chunks;
    }

    /// <summary>Generates count wavs of durationMs, 24 kHz mono 16-bit (the voice contract format).</summary>
    public static IReadOnlyList<string> GenerateWavs(string subDir, int count, int durationMs = 5000)
    {
        var dir = Path.Combine(ScratchRoot, subDir);
        Directory.CreateDirectory(dir);
        var paths = new string[count];
        for (var i = 0; i < count; i++)
        {
            var path = Path.Combine(dir, $"chunk-{i:D4}.wav");
            SoundStage.ToneGenerator.WriteSilence(path, durationMs);
            paths[i] = path;
        }
        return paths;
    }

    /// <summary>Generates one stereo 44.1 kHz wav (bed-like asset for the mood library).</summary>
    public static string GenerateBedWav(string subDir, string fileName, int durationMs = 30_000)
    {
        var dir = Path.Combine(ScratchRoot, subDir);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        SoundStage.ToneGenerator.WriteSineWave(
            path,
            new NAudio.Wave.WaveFormat(44100, 16, 2),
            durationMs,
            frequencyHz: 220.0,
            amplitude: 0.3);
        return path;
    }
}