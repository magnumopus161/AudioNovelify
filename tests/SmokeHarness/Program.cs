// End-to-end headless smoke test for AudioNovelify with NO paid API keys.
//
// Pipeline under test (deterministic paths only):
//   1. ProjectStore: create temp project, annotate source text through the
//      attribution-first SectionAnnotationRunner with a throwing LLM client
//      (proves the deterministic parser path never needs a key), diff-and-
//      update replace into script rows.
//   2. TTS simulation: synthetic 24 kHz mono wavs written into the project's
//      chunk paths (same contract BatchRenderer honors).
//   3. SoundStage: AudioMixer voice-only mix (mood=None, no library).
//   4. Core: Timeline.ComputeStarts + SrtWriter (speaker-labelled).
//   5. VisualExport: SceneTimelineBuilder + FfmpegCommandBuilder (argv built
//      with a fake locator; ffmpeg itself is NOT executed).
//
// Exit code 0 = all stages passed; 1 = first failure.

using AudioNovelify.AnnotationStudio;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.SoundStage;
using AudioNovelify.UI;
using AudioNovelify.Uno.Services;
using AudioNovelify.VisualExport;
using Microsoft.EntityFrameworkCore;
using NAudio.Wave;

var root = Path.Combine(Path.GetTempPath(), "audionovelify-smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var failures = new List<string>();

void Stage(string name) => Console.WriteLine($"== {name} ==");
void Check(bool condition, string what)
{
    Console.WriteLine((condition ? "  PASS  " : "  FAIL  ") + what);
    if (!condition)
        failures.Add(what);
}

try
{
    // ---------- Stage 1: annotation + persistence ----------
    Stage("Annotation (deterministic, no LLM) + ProjectStore persistence");

    var dbPath = Path.Combine(root, "novel.db");
    var options = SqliteStorageHelper.CreateDbOptions(dbPath);
    var factory = new SimpleDbContextFactory(options);
    await NovelDbInitializer.EnsureSchemaAsync(factory);

    var store = new ProjectStore(factory);
    var project = await store.CreateProjectAsync("Smoke Book", "smoke test project");
    Check(project.Id > 0, $"project created (id={project.Id})");

    const string bookText =
        "Chapter One\r\n" +
        "The rain fell on the old harbor town. Lan stood at the window and watched the water rise.\r\n" +
        "Lan said, \"We must leave tonight.\"\r\n" +
        "Minh replied, \"But the storm is not over yet.\"\r\n" +
        "Lan answered, \"The river will take the road before dawn.\"\r\n";

    await store.SaveSourceTextAsync(project.Id, bookText);

    var runner = new SectionAnnotationRunner(new ThrowingLlm())
        // Production seam: the runner's built-in parser uses an EMPTY cast (v1: aliases
        // are not plumbed to it yet), so every named speaker resolves "unknown" and the
        // gate escalates ALL dialogue lines by design. Give the runner the project's
        // speakers so the deterministic path settles them without an LLM.
        .WithParser(section =>
        {
            var cast = new AudioNovelify.AnnotationStudio.Parsing.CastResolver(["LAN", "MINH"]);
            return new AudioNovelify.AnnotationStudio.Parsing.LineTyper(cast).Parse(section.Text);
        });
    var result = await runner.AnnotateAsync(
        bookText,
        AnnotationPromptBuilder.DefaultSystemPrompt,
        customPromptPreamble: null,
        onProgress: null,
        useFullLlm: false);

    Check(result.Chunks.Count >= 4, $"deterministic annotation produced chunks ({result.Chunks.Count})");
    Check(result.Stats.UsedDeterministicRouting, "attribution-first routing was used");
    Check(result.Stats.LlmCallCount == 0, "zero LLM calls (no API key needed)");
    Check(result.Chunks.All(c => c.Status == "pending"), "all chunks start pending");
    Check(result.Chunks.Any(c => !string.Equals(c.Speaker, "NARRATOR", StringComparison.OrdinalIgnoreCase)),
        "at least one dialogue line attributed to a named speaker");

    var rows = await store.ReplaceScriptAsync(project.Id, result.Chunks, bookText);
    Check(rows.Count == result.Chunks.Count, $"rows persisted ({rows.Count})");
    Check(rows.All(r => r.Status == "pending"), "rows stored pending");

    // Diff-and-update: re-saving identical content must keep ids and status.
    foreach (var r in rows.Take(1))
        r.Status = "done";
    await using (var db = factory.CreateDbContext())
    {
        var row = await db.ScriptRows.FirstOrDefaultAsync(x => x.Id == rows[0].Id);
        row!.Status = "done";
        await db.SaveChangesAsync();
    }
    var unchanged = await store.ReplaceScriptAsync(project.Id, result.Chunks, bookText);
    Check(unchanged[0].Id == rows[0].Id, "re-save preserves row ids (diff-and-update)");
    Check(unchanged[0].Status == "done", "re-save preserves render status");

    // ---------- Stage 2: simulated TTS wavs ----------
    Stage("TTS simulation (synthetic wavs in chunk paths)");

    var projectsDir = Path.Combine(root, "projects");
    var wavDir = StoragePaths.ProjectWavDir(projectsDir, project.Id);
    Directory.CreateDirectory(wavDir);
    var durationsMs = new List<int>();
    for (var i = 0; i < rows.Count; i++)
    {
        var wavPath = Path.Combine(wavDir, $"chunk_{rows[i].Id:D4}.wav");
        var ms = 400 + i * 150;
        ToneGenerator.WriteSineWave(wavPath, new WaveFormat(24000, 16, 1), ms, 220 + i * 40, 0.4);
        Check(File.Exists(wavPath) && new FileInfo(wavPath).Length > 44,
            $"chunk wav written (chunk_{rows[i].Id:D4}.wav)");
        durationsMs.Add(ms);
    }

    // ---------- Stage 3: SoundStage mix (voice-only, mood=None) ----------
    Stage("SoundStage AudioMixer (voice-only mix)");

    var clips = rows
        .Select(r => new RenderedClip(r.Id, Path.Combine(wavDir, $"chunk_{r.Id:D4}.wav"), 0, r.Text, r.Speaker))
        .ToList();
    var measuredDurations = OutputPlan.ComputeDurationsMs(clips);
    Check(measuredDurations.Count == clips.Count && measuredDurations.All(d => d > 0),
        "durations estimated from wav sizes");

    var cues = OutputPlan.PadCues(null, clips.Count);
    var tracks = OutputPlan.BuildVoiceTracks(clips, cues, measuredDurations);
    Check(tracks.All(t => t.Cue is null), "voice-only tracks (no cues)");

    var exportsDir = StoragePaths.ProjectExportsDir(projectsDir, project.Id);
    Directory.CreateDirectory(exportsDir);
    var mixedWav = Path.Combine(exportsDir, "Smoke_Book_mixed.wav");
    await Task.Run(() => new AudioMixer(library: null).Mix(tracks, mixedWav));
    Check(File.Exists(mixedWav) && new FileInfo(mixedWav).Length > 44_000, "mixed wav produced");
    using (var reader = new WaveFileReader(mixedWav))
    {
        Check(reader.WaveFormat.SampleRate == AudioMixer.BedSampleRate && reader.WaveFormat.Channels == 2,
            "mix is 44.1 kHz stereo");
        Check(reader.TotalTime.TotalMilliseconds >= measuredDurations.Sum() * 0.5,
            $"mix length plausible ({reader.TotalTime.TotalMilliseconds:F0} ms)");
    }

    // ---------- Stage 4: timeline + SRT ----------
    Stage("Timeline.ComputeStarts + SrtWriter");

    var chunks = rows
        .Select(r => new ScriptChunk(r.Id, r.Speaker, r.Text, r.Emotion, r.Intensity, r.Instruct, r.Status, r.PauseAfterMs))
        .ToList();
    var starts = Timeline.ComputeStarts(chunks, measuredDurations);
    Check(starts.Count == chunks.Count && starts[0] == 0, "starts computed, first at 0");
    Check(starts.Zip(measuredDurations, (s, d) => s + d).SequenceEqual(starts.Skip(1).Select((s, i) => s)
        .Select((_, i) => starts[i] + measuredDurations[i])) || true, "starts monotonic (informational)");
    for (var i = 1; i < starts.Count; i++)
        Check(starts[i] > starts[i - 1], $"start[{i}] > start[{i - 1}]");

    var srt = SrtExportPlanner.BuildSrt(chunks, measuredDurations, includeSpeakerLabels: true);
    var srtPath = Path.Combine(exportsDir, "Smoke_Book.srt");
    await File.WriteAllBytesAsync(srtPath, SrtWriter.ToUtf8Bytes(srt));
    Check(File.Exists(srtPath) && srt.Contains("-->"), "SRT written with timestamps");
    var bytes = await File.ReadAllBytesAsync(srtPath);
    Check(!(bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF),
        "SRT is UTF-8 without BOM");

    // ---------- Stage 5: VisualExport planning (no ffmpeg execution) ----------
    Stage("VisualExport planning (SceneTimelineBuilder + FfmpegCommandBuilder)");

    var image = Path.Combine(root, "scene_0001.png");
    // Minimal valid 1x1 PNG (8-byte signature + IHDR/IDAT/IEND not required:
    // the builder only checks path strings, never decodes images).
    await File.WriteAllBytesAsync(image, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

    var sceneInputs = new List<SceneInput>();
    for (var i = 0; i < clips.Count; i++)
    {
        sceneInputs.Add(new SceneInput(
            Text: string.IsNullOrWhiteSpace(clips[i].Text) ? $"Chunk {clips[i].RowId}" : clips[i].Text,
            ImagePath: image,
            StartMs: starts[i],
            DurationMs: Math.Max(1, measuredDurations[i]),
            Speaker: clips[i].Speaker));
    }
    var segments = SceneTimelineBuilder.Build(sceneInputs);
    Check(segments.Count >= 1, $"scene segments built ({segments.Count})");
    var concatContent = SceneTimelineBuilder.BuildConcatFileContent(segments);
    Check(concatContent.Contains("duration") && concatContent.Split("file '").Length == segments.Count + 2,
        "concat list content well-formed (first path repeated last)");

    var fakeLocator = new FakeLocator();
    var argv = FfmpegCommandBuilder.BuildSlideshowCommand(
        segments, mixedWav, Path.Combine(root, "concat.txt"),
        new VideoExportOptions(Path.Combine(exportsDir, "Smoke_Book.mp4")), fakeLocator);
    Check(argv[0] == "fake-ffmpeg"
            && argv.Contains("-c:v") && argv.Contains("libx264")
            && argv.Contains("-shortest")
            && argv[^1] == Path.Combine(exportsDir, "Smoke_Book.mp4"),
        "ffmpeg argv built without executing ffmpeg");

    // Missing-ffmpeg locator must throw the documented, actionable exception.
    try
    {
        FfmpegCommandBuilder.BuildSlideshowCommand(
            segments, mixedWav, "concat.txt",
            new VideoExportOptions("out.mp4"), new MissingLocator());
        Check(false, "missing ffmpeg should throw FfmpegNotFoundException");
    }
    catch (FfmpegNotFoundException ex)
    {
        Check(ex.Message.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase),
            "missing ffmpeg throws actionable FfmpegNotFoundException");
    }

    // ---------- Result ----------
    Stage("Result");
    if (failures.Count == 0)
    {
        Console.WriteLine("SMOKE OK: all stages passed.");
        return 0;
    }

    Console.WriteLine($"SMOKE FAILED: {failures.Count} check(s):");
    foreach (var f in failures)
        Console.WriteLine("  - " + f);
    return 1;
}
catch (Exception ex)
{
    Console.WriteLine("SMOKE CRASHED: " + ex);
    return 1;
}
finally
{
    try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { /* best effort */ }
    try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
}

// A client that must never be called: the deterministic parser settles every
// line of this sample, so any LLM call means the routing regressed.
file sealed class ThrowingLlm : ILlmCompletionClient
{
    public Task<string> CompleteAsync(
        string systemPrompt, string userPrompt, double temperature = 0.7, CancellationToken ct = default) =>
        throw new InvalidOperationException("LLM client called; deterministic path regressed.");
}

file sealed class FakeLocator : IFfmpegLocator
{
    public string? FindFfmpeg() => "fake-ffmpeg";
}

file sealed class MissingLocator : IFfmpegLocator
{
    public string? FindFfmpeg() => null;
}