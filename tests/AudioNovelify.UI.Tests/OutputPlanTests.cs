using AudioNovelify.Core;
using AudioNovelify.SoundStage;
using AudioNovelify.Uno.Services;
using AudioNovelify.VisualExport;
using Xunit;
using Timeline = AudioNovelify.Core.Timeline;

namespace AudioNovelify.UI.Tests;

// Source-linked from the Uno app's Services folder (same as ConfigurationStore
// is tested from AudioNovelify.UI): the Uno csproj targets net10.0-desktop and
// cannot be referenced by this net10.0 test project, so these pure planning
// files are compiled directly here and tested with fake inputs.
/// <summary>
/// Tests for the Result-screen wiring logic: scene-cue fallback, scene list
/// building from chunk wavs, duration computation, and the manual-folder
/// scene image provider. Fake inputs only; no UI, no ffmpeg.
/// </summary>
public class OutputPlanTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "AudioNovelifyOutputPlanTests_" + Guid.NewGuid().ToString("N"));

    public OutputPlanTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { }
    }

    private string WriteFakeWav(string name, int durationMs)
    {
        var path = Path.Combine(_tempDir, name);
        ToneGenerator.WriteSilence(path, durationMs);
        return path;
    }

    private static RenderedClip Clip(int id, string wav, string text = "hello", string? speaker = "A") =>
        new(id, wav, DurationMs: 0, text, speaker);

    // ---- ComputeDurationsMs -------------------------------------------------

    [Fact]
    public void ComputeDurationsMs_reads_24k_mono_wav_length()
    {
        var wav = WriteFakeWav("chunk.wav", 1000);
        var clips = new[] { Clip(1, wav) };

        var durations = OutputPlan.ComputeDurationsMs(clips);

        Assert.Single(durations);
        Assert.InRange(durations[0], 995, 1005); // 1000ms ± rounding
    }

    [Fact]
    public void ComputeDurationsMs_missing_file_falls_back_to_default()
    {
        var clips = new[] { Clip(1, Path.Combine(_tempDir, "nope.wav")) };

        var durations = OutputPlan.ComputeDurationsMs(clips, defaultMs: 750);

        Assert.Equal(750, durations[0]);
    }

    // ---- BuildVoiceTracks / cue fallback ------------------------------------

    [Fact]
    public void BuildVoiceTracks_null_cues_produce_voice_only_tracks()
    {
        var wav1 = WriteFakeWav("a.wav", 500);
        var wav2 = WriteFakeWav("b.wav", 500);
        // Distinct speakers with no explicit PauseAfterMs => between-speaker pause.
        var clips = new[] { Clip(1, wav1, speaker: "A"), Clip(2, wav2, speaker: "B") };
        var durations = new[] { 500, 500 };

        var tracks = OutputPlan.BuildVoiceTracks(clips, cues: null, durations);

        Assert.Equal(2, tracks.Count);
        Assert.All(tracks, t => Assert.Null(t.Cue));
        // Timeline.ComputeStarts: first at 0, second after the gap.
        Assert.Equal(0, tracks[0].StartMs);
        Assert.Equal(500 + Timeline.PauseBetweenSpeakersMs, tracks[1].StartMs);
    }

    [Fact]
    public void BuildVoiceTracks_short_cue_list_pads_with_null_cues()
    {
        var wav1 = WriteFakeWav("a.wav", 500);
        var wav2 = WriteFakeWav("b.wav", 500);
        var clips = new[] { Clip(1, wav1), Clip(2, wav2) };
        var durations = new[] { 500, 500 };
        var cues = new SceneCue?[] { null }; // one short of clips

        var tracks = OutputPlan.BuildVoiceTracks(clips, cues, durations);

        Assert.Null(tracks[0].Cue);
        Assert.Null(tracks[1].Cue); // fallback, never crash
    }

    [Fact]
    public void BuildVoiceTracks_passes_cues_through_by_index()
    {
        var wav1 = WriteFakeWav("a.wav", 500);
        var wav2 = WriteFakeWav("b.wav", 500);
        var clips = new[] { Clip(1, wav1), Clip(2, wav2) };
        var durations = new[] { 500, 500 };
        var cue = new SceneCue(SceneMood.Tense, "rain", Array.Empty<SfxEvent>());
        var cues = new SceneCue?[] { null, cue };

        var tracks = OutputPlan.BuildVoiceTracks(clips, cues, durations);

        Assert.Null(tracks[0].Cue);
        Assert.Same(cue, tracks[1].Cue);
    }

    [Fact]
    public void BuildVoiceTracks_mismatched_durations_throws()
    {
        var clips = new[] { Clip(1, "x.wav") };

        Assert.Throws<ArgumentException>(
            () => OutputPlan.BuildVoiceTracks(clips, null, new[] { 100, 200 }));
    }

    // ---- ResultComponent scene-input building (mirrored logic) --------------

    [Fact]
    public void Scene_inputs_use_timeline_starts_and_durations()
    {
        // BuildSceneInputs lives on the Uno Component (untestable from here), so
        // we exercise the identical planning path through OutputPlan + Timeline.
        var wav1 = WriteFakeWav("a.wav", 500);
        var wav2 = WriteFakeWav("b.wav", 300);
        var clips = new[]
        {
            Clip(1, wav1, "line one", "A"),
            Clip(2, wav2, "line two", "B"),
        };
        var durations = new[] { 500, 300 };
        var clipList = new List<RenderedClip>(clips);

        var chunks = clipList.Select(c => new ScriptChunk(
            c.RowId, c.Speaker!, c.Text, "neutral", 0, "", "done")).ToList();
        var starts = Timeline.ComputeStarts(chunks, durations);
        var scenes = new List<SceneInput>();
        for (var i = 0; i < clipList.Count; i++)
            scenes.Add(new SceneInput(clipList[i].Text, "img.png", starts[i], durations[i], clipList[i].Speaker));

        var segments = SceneTimelineBuilder.Build(scenes);

        Assert.Equal(2, segments.Count);
        Assert.Equal(0, segments[0].StartMs);
        Assert.Equal(500 + Timeline.PauseBetweenSpeakersMs, segments[1].StartMs);
        Assert.Equal(500, segments[0].DurationMs);
        Assert.Equal(300, segments[1].DurationMs);
    }

    [Fact]
    public void Scene_list_with_zero_duration_is_rejected_by_builder_but_clamped_by_export_path()
    {
        // SceneTimelineBuilder deliberately rejects non-positive durations; the
        // Result-screen export path clamps before building (Math.Max(1, ms)).
        Assert.Throws<ArgumentException>(() => SceneTimelineBuilder.Build(new[]
        {
            new SceneInput("t", "img.png", 0, 0, "A"),
        }));

        var segments = SceneTimelineBuilder.Build(new[]
        {
            new SceneInput("t", "img.png", 0, Math.Max(1, 0), "A"),
        });
        Assert.Equal(SceneTimelineBuilder.MinDurationMs, segments[0].DurationMs);
    }
}

/// <summary>Manual-folder scene image provider v1.</summary>
public class FolderSceneImageProviderTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "AudioNovelifySceneImageTests_" + Guid.NewGuid().ToString("N"));

    public FolderSceneImageProviderTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { }
    }

    private string WriteImage(string name)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        return path;
    }

    [Fact]
    public void Resolves_chunk_id_with_padding_and_extension_preference()
    {
        var png = WriteImage("0007.png");
        var provider = new FolderSceneImageProvider(_tempDir);

        Assert.Equal(png, provider.ResolveImage(7));
    }

    [Fact]
    public void Tries_alternative_extensions_in_order()
    {
        var jpg = WriteImage("0007.jpg");
        var provider = new FolderSceneImageProvider(_tempDir);

        Assert.Equal(jpg, provider.ResolveImage(7));
    }

    [Fact]
    public void Missing_image_falls_back_to_placeholder()
    {
        var placeholder = WriteImage("placeholder.png");
        var provider = new FolderSceneImageProvider(_tempDir, placeholder);

        Assert.Equal(placeholder, provider.ResolveImage(42));
    }

    [Fact]
    public void Missing_image_without_placeholder_returns_null()
    {
        var provider = new FolderSceneImageProvider(_tempDir);

        Assert.Null(provider.ResolveImage(42));
    }

    [Fact]
    public void Missing_folder_never_throws()
    {
        var provider = new FolderSceneImageProvider(Path.Combine(_tempDir, "does-not-exist"));

        Assert.Null(provider.ResolveImage(1));
    }
}