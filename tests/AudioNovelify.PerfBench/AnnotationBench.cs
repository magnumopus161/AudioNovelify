using AudioNovelify.AnnotationStudio;
using AudioNovelify.AnnotationStudio.Parsing;
using AudioNovelify.Core;

namespace AudioNovelify.PerfBench;

/// <summary>
/// Annotation-layer benchmarks: NovelSectionSplitter on a 100k-char VI novel,
/// PunctuationPauser x10k lines, deterministic parser (LineTyper) x10k lines,
/// EmotionProsodyMapper x10k.
/// </summary>
public static class AnnotationBench
{
    public static async Task RunAsync()
    {
        // ---- NovelSectionSplitter on a ~100k-char Vietnamese novel ----
        var novel = Fixtures.VietnameseNovel(100_000);
        await Bench.RunAsync(
            "Annotation", "NovelSectionSplitter.Split 100k-char VI novel", "NovelSectionSplitter",
            iterations: 20, opsPerIteration: 1,
            syncAction: () =>
            {
                var sections = NovelSectionSplitter.Split(novel);
                GC.KeepAlive(sections);
            },
            extras: e => e["chars"] = novel.Length);

        var lines = Fixtures.ScriptLines(10_000);

        // ---- PunctuationPauser x10k lines ----
        await Bench.RunAsync(
            "Annotation", "PunctuationPauser.Analyze x10k lines", "PunctuationPauser",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () =>
            {
                foreach (var line in lines)
                {
                    var cues = PunctuationPauser.Analyze(line);
                    GC.KeepAlive(cues);
                }
            });

        // ComputePauseAfterMs is the hot path the render loop actually calls.
        await Bench.RunAsync(
            "Annotation", "PunctuationPauser.ComputePauseAfterMs x10k", "PunctuationPauser",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () =>
            {
                foreach (var line in lines)
                {
                    var ms = PunctuationPauser.ComputePauseAfterMs(line);
                    GC.KeepAlive(ms);
                }
            });

        // ---- Deterministic parser (LineTyper) x10k lines ----
        var cast = new CastResolver(
            new[] { "Lan", "Minh", "Hương", "Tuấn", "NARRATOR" },
            new Dictionary<string, string> { ["anh Minh"] = "Minh", ["cô Lan"] = "Lan" });
        var typer = new LineTyper(cast);

        await Bench.RunAsync(
            "Annotation", "LineTyper.Parse x10k lines", "LineTyper",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () =>
            {
                foreach (var line in lines)
                {
                    var parsed = typer.Parse(line);
                    GC.KeepAlive(parsed);
                }
            });

        // Full-document parse: one 100k-char pass through the same parser.
        await Bench.RunAsync(
            "Annotation", "LineTyper.Parse 100k-char document", "LineTyper",
            iterations: 5, opsPerIteration: 1,
            syncAction: () =>
            {
                var parsed = typer.Parse(novel);
                GC.KeepAlive(parsed);
            },
            extras: e => e["chars"] = novel.Length);

        // ---- EmotionProsodyMapper x10k ----
        var emotions = Emotion.All;
        var rng = new Random(7);
        await Bench.RunAsync(
            "Annotation", "EmotionProsodyMapper.Map x10k", "EmotionProsodyMapper",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () =>
            {
                for (var i = 0; i < 10_000; i++)
                {
                    var directive = EmotionProsodyMapper.Map(new ProsodyRequest(
                        emotions[rng.Next(emotions.Count)],
                        Math.Round(rng.NextDouble(), 2),
                        "vi",
                        i % 5 == 0 ? "read gently" : null),
                        RenderProviderKind.Generic);
                    GC.KeepAlive(directive);
                }
            });

        // ElevenLabs path (extra field computation + stability).
        await Bench.RunAsync(
            "Annotation", "EmotionProsodyMapper.Map (ElevenLabs) x10k", "EmotionProsodyMapper",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () =>
            {
                for (var i = 0; i < 10_000; i++)
                {
                    var directive = EmotionProsodyMapper.Map(new ProsodyRequest(
                        emotions[rng.Next(emotions.Count)],
                        Math.Round(rng.NextDouble(), 2),
                        "en"),
                        RenderProviderKind.ElevenLabs);
                    GC.KeepAlive(directive);
                }
            });
    }
}