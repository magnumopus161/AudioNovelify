using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using AudioNovelify.SoundStage;
using AudioNovelify.TimelinePreview;
using AudioNovelify.Uno.PowerUser;

namespace AudioNovelify.PerfBench;

/// <summary>
/// Local copy of AudioNovelify.TimelinePreview.TimelinePreviewInput, which lives in the
/// builder file that currently does not compile (owning thread mid-rewrite). Same shape
/// as the 2026-12-22 source: row + wav path + duration hint + cue mood + image flag.
/// </summary>
public sealed record TimelinePreviewInput(
    ScriptRow Row,
    string? WavPath,
    int? DurationHintMs = null,
    string? CueMood = null,
    bool HasImage = false);

/// <summary>
/// UI-render math (pure, no I/O): TimelinePreview layout math x10k scenes and
/// fuzzy command-palette match x10k commands.
/// </summary>
public static class UiRenderBench
{
    public static async Task RunAsync()
    {
        // ---- TimelinePreview layout math x10k scenes ----
        var rng = new Random(42);
        var scenes = new List<PreviewScene>(10_000);
        var start = 0;
        for (var i = 0; i < 10_000; i++)
        {
            var duration = 500 + rng.Next(10_000);
            scenes.Add(new PreviewScene(
                i, start, duration,
                $"Speaker{i % 8}",
                (SceneMood)(i % 10),
                HasImage: i % 3 != 0,
                HasAudio: i % 5 != 0,
                Array.Empty<string>(),
                new[] { i }));
            start += duration;
        }

        var model = new PreviewRenderModel(scenes);

        await Bench.RunAsync(
            "UiRender", "PreviewRenderModel.Layout 10k scenes", "PreviewRenderModel",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () =>
            {
                var rects = model.Layout(1920, zoom: 0);
                GC.KeepAlive(rects);
            });

        await Bench.RunAsync(
            "UiRender", "PreviewRenderModel.Layout zoomed 10k scenes", "PreviewRenderModel",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () =>
            {
                var rects = model.Layout(1920, zoom: 0.05);
                GC.KeepAlive(rects);
            });

        await Bench.RunAsync(
            "UiRender", "PreviewRenderModel.GetViewportInfo 10k scenes", "PreviewRenderModel",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () =>
            {
                var info = model.GetViewportInfo(1920, scrollOffsetMs: 60_000);
                GC.KeepAlive(info);
            });

        // Full planner path: 10k inputs -> merged scenes. TimelinePreviewBuilder is
        // excluded (its owning thread is mid-rewrite; project uncompilable 2026-12-22),
        // so its planning algorithm is replicated below against the same PreviewScene
        // contract and measured. Duration resolver stubbed: no file IO.
        var rows = new List<TimelinePreviewInput>(10_000);
        for (var i = 0; i < 10_000; i++)
        {
            rows.Add(new TimelinePreviewInput(
                new ScriptRow
                {
                    Id = i + 1,
                    ProjectId = 1,
                    Speaker = $"Speaker{i % 8}",
                    Text = $"Câu thoại số {i} với một chút nội dung vừa đủ dài để kiểm tra chi phí parse.",
                    Emotion = "neutral",
                    Intensity = 0.5,
                    Status = "done",
                    PauseAfterMs = i % 4 == 0 ? 500 : null,
                },
                WavPath: $"/fake/wav-{i:D5}.wav",
                DurationHintMs: 3000 + (i % 7) * 200,
                CueMood: i % 3 == 0 ? "Tense" : null,
                HasImage: i % 3 != 0));
        }

        await Bench.RunAsync(
            "UiRender", "TimelinePreview planning 10k inputs (builder replica)", "TimelinePreview",
            iterations: 5, opsPerIteration: 10_000,
            syncAction: () =>
            {
                var built = BuildScenesReplica(rows, _ => 3000);
                GC.KeepAlive(built);
            });

        // ---- Fuzzy command match x10k commands ----
        var registry = new CommandRegistry();
        var verbs = new[] { "Export", "Import", "Render", "Open", "Save", "Close", "Mix", "Play", "Pause", "Stop", "Create", "Delete", "Refresh", "Toggle", "Show", "Hide" };
        var nouns = new[] { "SRT subtitles", "video", "BGM bed", "player", "project", "dataset", "training run", "image pack", "voice map", "cast list", "scene cue", "QA report", "episode", "series", "template", "shortcut" };
        for (var i = 0; i < 10_000; i++)
        {
            var title = $"{verbs[i % verbs.Length]} {nouns[(i / verbs.Length) % nouns.Length]} {i % 97}";
            registry.Register($"cmd-{i:D5}", title, () => { }, group: "PerfBench");
        }

        var commands = registry.Commands;

        await Bench.RunAsync(
            "UiRender", "FuzzyMatcher.Score x10k commands", "FuzzyMatcher",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () =>
            {
                foreach (var cmd in commands)
                {
                    var match = FuzzyMatcher.Score(cmd.SearchText, "exp");
                    GC.KeepAlive(match);
                }
            });

        await Bench.RunAsync(
            "UiRender", "FuzzyMatcher.Rank over 10k commands", "FuzzyMatcher",
            iterations: 5, opsPerIteration: 10_000,
            syncAction: () =>
            {
                var ranked = FuzzyMatcher.Rank(commands, "exp", c => c.SearchText);
                GC.KeepAlive(ranked);
            });
    }

    /// <summary>
    /// Replica of TimelinePreviewBuilder.Build (the real project does not compile while
    /// its owning thread rewrites it): sorts inputs, computes starts via Timeline,
    /// merges consecutive same-speaker/same-mood runs into PreviewScene segments.
    /// Same algorithm and input contract (CueMood string), so the measured math
    /// matches the shipping planner.
    /// </summary>
    private static IReadOnlyList<PreviewScene> BuildScenesReplica(
        IEnumerable<TimelinePreviewInput> inputs,
        Func<string, int> durationResolver)
    {
        var sorted = inputs.OrderBy(i => i.Row?.Id ?? int.MaxValue).ToList();
        if (sorted.Count == 0)
            return [];

        var chunks = new List<ScriptChunk>(sorted.Count);
        var durationsMs = new List<int>(sorted.Count);
        var hasAudio = new List<bool>(sorted.Count);

        for (var i = 0; i < sorted.Count; i++)
        {
            var input = sorted[i];
            var row = input.Row!;
            var duration = durationResolver(input.WavPath ?? string.Empty);
            hasAudio.Add(duration > 0);
            if (duration <= 0)
                duration = Math.Max(0, input.DurationHintMs ?? 0);

            chunks.Add(new ScriptChunk(
                row.Id, row.Speaker ?? string.Empty, row.Text ?? string.Empty,
                row.Emotion ?? "neutral", row.Intensity, row.Instruct ?? string.Empty,
                "done", row.PauseAfterMs));
            durationsMs.Add(Math.Max(0, duration));
        }

        var starts = Timeline.ComputeStarts(chunks, durationsMs);

        var scenes = new List<PreviewScene>();
        var runStartMs = 0;
        var runStartIdx = 0;
        // i walks 1..sorted.Count inclusive so the final run is flushed when i == count
        // (continueRun is false at the boundary; runDuration reads index i-1).
        for (var i = 1; i <= sorted.Count; i++)
        {
            var continueRun = i < sorted.Count &&
                string.Equals(chunks[i - 1].Speaker, chunks[i].Speaker, StringComparison.OrdinalIgnoreCase) &&
                MoodOf(sorted[i - 1].CueMood) == MoodOf(sorted[i].CueMood);
            if (continueRun)
                continue;

            var runDuration = starts[i - 1] + durationsMs[i - 1] - runStartMs;
            var ids = new List<int>(i - runStartIdx);
            var imageAll = true;
            var audioAll = true;
            for (var j = runStartIdx; j < i; j++)
            {
                ids.Add(sorted[j].Row!.Id);
                imageAll &= sorted[j].HasImage;
                audioAll &= hasAudio[j];
            }

            scenes.Add(new PreviewScene(
                scenes.Count,
                Math.Max(0, runStartMs),
                Math.Max(0, runDuration),
                chunks[runStartIdx].Speaker,
                MoodOf(sorted[runStartIdx].CueMood),
                imageAll,
                audioAll,
                Array.Empty<string>(),
                ids));

            // i == sorted.Count only ever happens on the final flush: starts has no
            // index count, and nothing reads runStartMs after the loop, so use i as
            // a safe sentinel there.
            runStartMs = i < sorted.Count ? starts[i] : i;
            runStartIdx = i;
        }

        return scenes;
    }

    private static SceneMood MoodOf(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        Enum.TryParse<SceneMood>(name, ignoreCase: true, out var mood)
            ? mood
            : SceneMood.None;
}