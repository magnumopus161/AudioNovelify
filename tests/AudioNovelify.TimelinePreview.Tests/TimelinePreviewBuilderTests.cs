using AudioNovelify.Infrastructure;
using AudioNovelify.SoundStage;
using AudioNovelify.TimelinePreview;

namespace AudioNovelify.TimelinePreview.Tests;

public static class TestData
{
    /// <summary>Minimal ScriptRow; only Id/Speaker/Text matter for previews.</summary>
    public static ScriptRow Row(
        int id,
        string speaker = "Alice",
        string text = "hello",
        int? pauseAfterMs = null) => new()
    {
        Id = id,
        Speaker = speaker,
        Text = text,
        PauseAfterMs = pauseAfterMs,
    };

    public static SceneCue? Cue(SceneMood mood) =>
        mood == SceneMood.None ? null : new SceneCue(mood, null, Array.Empty<SfxEvent>());
}

public class TimelinePreviewBuilderTests
{
    private static IReadOnlyList<PreviewScene> Build(params TimelinePreviewInput[] inputs) =>
        TimelinePreviewBuilder.Build(inputs);

    [Fact]
    public void Build_Empty_ReturnsEmptyList()
    {
        var scenes = Build();
        Assert.Empty(scenes);
    }

    [Fact]
    public void Build_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => TimelinePreviewBuilder.Build(null!));
    }

    [Fact]
    public void Build_SingleRow_OneSceneWithGivenDuration()
    {
        var scenes = Build(new TimelinePreviewInput(
            TestData.Row(1), "chunk_0001.wav", DurationHintMs: 1200));

        var scene = Assert.Single(scenes);
        Assert.Equal(0, scene.Index);
        Assert.Equal(0, scene.StartMs);
        Assert.Equal(1200, scene.DurationMs);
        Assert.Equal("Alice", scene.Speaker);
        Assert.Equal([1], scene.ChunkIds);
    }

    [Fact]
    public void Build_UnsortedRows_AreSortedByIdAndIndexedContiguously()
    {
        var scenes = Build(
            new TimelinePreviewInput(TestData.Row(3, "Carl", pauseAfterMs: 0), null, DurationHintMs: 300),
            new TimelinePreviewInput(TestData.Row(1, "Alice", pauseAfterMs: 0), null, DurationHintMs: 300),
            new TimelinePreviewInput(TestData.Row(2, "Bob", pauseAfterMs: 0), null, DurationHintMs: 300));

        Assert.Equal([1, 2, 3], scenes.Select(s => s.ChunkIds.Single()).ToList());
        Assert.Equal([0, 1, 2], scenes.Select(s => s.Index).ToList());
        Assert.Equal([0, 300, 600], scenes.Select(s => s.StartMs).ToList());
    }

    [Fact]
    public void Build_DifferentSpeakers_NotMerged_StartsFollowPauseRule()
    {
        // Alice (0..1000), gap 500 (different speaker), Bob starts at 1500.
        var scenes = Build(
            new TimelinePreviewInput(TestData.Row(1, "Alice"), null, DurationHintMs: 1000),
            new TimelinePreviewInput(TestData.Row(2, "Bob"), null, DurationHintMs: 800));

        Assert.Equal(2, scenes.Count);
        Assert.Equal("Alice", scenes[0].Speaker);
        Assert.Equal(0, scenes[0].StartMs);
        Assert.Equal(1000, scenes[0].DurationMs);
        Assert.Equal("Bob", scenes[1].Speaker);
        Assert.Equal(1500, scenes[1].StartMs);
        Assert.Equal(800, scenes[1].DurationMs);
    }

    [Fact]
    public void Build_SameSpeakerSameMood_MergedIntoOneScene()
    {
        // Same speaker, both cues None mood => merge; gap (250, same speaker)
        // stays inside the merged duration.
        var scenes = Build(
            new TimelinePreviewInput(TestData.Row(1, "Alice"), null, DurationHintMs: 1000),
            new TimelinePreviewInput(TestData.Row(2, "Alice"), null, DurationHintMs: 700));

        var scene = Assert.Single(scenes);
        Assert.Equal("Alice", scene.Speaker);
        Assert.Equal(0, scene.StartMs);
        Assert.Equal(1950, scene.DurationMs); // 1000 + 250 gap + 700
        Assert.Equal([1, 2], scene.ChunkIds);
    }

    [Fact]
    public void Build_SameSpeakerDifferentMood_NotMerged()
    {
        var scenes = Build(
            new TimelinePreviewInput(TestData.Row(1, "Alice"), null, DurationHintMs: 1000,
                CueMood: "Tense"),
            new TimelinePreviewInput(TestData.Row(2, "Alice"), null, DurationHintMs: 700,
                CueMood: "Romance"));

        Assert.Equal(2, scenes.Count);
        Assert.Equal(SceneMood.Tense, scenes[0].Mood);
        Assert.Equal(SceneMood.Romance, scenes[1].Mood);
        Assert.Equal(1250, scenes[1].StartMs); // 1000 + 250 gap (same speaker)
    }

    [Fact]
    public void Build_SameSpeakerSameMoodButPauseAfter_MergesAcrossGap()
    {
        var scenes = Build(
            new TimelinePreviewInput(TestData.Row(1, "Alice", pauseAfterMs: 900), null, DurationHintMs: 500,
                CueMood: "Battle"),
            new TimelinePreviewInput(TestData.Row(2, "Alice"), null, DurationHintMs: 500,
                CueMood: "Battle"));

        var scene = Assert.Single(scenes);
        Assert.Equal(1900, scene.DurationMs); // 500 + 900 pause + 500
    }

    [Fact]
    public void Build_MissingWav_UsesHintAndFlagsMissingAudio()
    {
        var scenes = Build(new TimelinePreviewInput(
            TestData.Row(1), WavPath: null, DurationHintMs: 400));

        var scene = Assert.Single(scenes);
        Assert.False(scene.HasAudio);
        Assert.Equal(400, scene.DurationMs);
        Assert.Contains(TimelinePreviewBuilder.FlagMissingAudio, scene.QaFlags);
    }

    [Fact]
    public void Build_MissingWavNoHint_ZeroDurationClampedAndFlagged()
    {
        var scenes = Build(new TimelinePreviewInput(TestData.Row(1), WavPath: null));

        var scene = Assert.Single(scenes);
        Assert.Equal(0, scene.DurationMs);
        Assert.Contains(TimelinePreviewBuilder.FlagZeroDuration, scene.QaFlags);
    }

    [Fact]
    public void Build_NegativeHint_ClampedToZero()
    {
        var scenes = Build(new TimelinePreviewInput(TestData.Row(1), null, DurationHintMs: -50));
        Assert.Equal(0, Assert.Single(scenes).DurationMs);
    }

    [Fact]
    public void Build_RealWavFile_MeasuredDurationUsed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tpb_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var wav = Path.Combine(dir, "chunk.wav");
            ToneGenerator.WriteSineWave(wav, new NAudio.Wave.WaveFormat(24000, 16, 1), 750);

            var scenes = Build(new TimelinePreviewInput(
                TestData.Row(1), wav, DurationHintMs: 9999));

            var scene = Assert.Single(scenes);
            Assert.True(scene.HasAudio);
            Assert.InRange(scene.DurationMs, 748, 752);
            Assert.DoesNotContain(TimelinePreviewBuilder.FlagMissingAudio, scene.QaFlags);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Build_GarbageWavFile_FallsBackToHint_NoThrow()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tpb_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var wav = Path.Combine(dir, "chunk.wav");
            File.WriteAllText(wav, "this is not a wav");

            var scenes = Build(new TimelinePreviewInput(
                TestData.Row(1), wav, DurationHintMs: 600));

            var scene = Assert.Single(scenes);
            Assert.False(scene.HasAudio);
            Assert.Equal(600, scene.DurationMs);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Build_ResolveWavDurationMs_MissingOrGarbage_ReturnsZero()
    {
        Assert.Equal(0, TimelinePreviewBuilder.ResolveWavDurationMs(null!));
        Assert.Equal(0, TimelinePreviewBuilder.ResolveWavDurationMs("  "));
        Assert.Equal(0, TimelinePreviewBuilder.ResolveWavDurationMs(@"C:\nope\missing.wav"));

        var dir = Path.Combine(Path.GetTempPath(), "tpb_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var bad = Path.Combine(dir, "bad.wav");
            File.WriteAllText(bad, "junk");
            Assert.Equal(0, TimelinePreviewBuilder.ResolveWavDurationMs(bad));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Build_MergedScene_QaFlagsReflectWorstCaseAcrossRun()
    {
        // Chunk 1: image, no text flags clear; chunk 2: no image, empty text.
        // Merged run must report missing-image and missing-text.
        var scenes = Build(
            new TimelinePreviewInput(TestData.Row(1, "Alice"), null, DurationHintMs: 500, HasImage: true),
            new TimelinePreviewInput(TestData.Row(2, "Alice", text: ""), null, DurationHintMs: 500, HasImage: false));

        var scene = Assert.Single(scenes);
        Assert.False(scene.HasImage);
        Assert.Contains(TimelinePreviewBuilder.FlagMissingImage, scene.QaFlags);
        Assert.Contains(TimelinePreviewBuilder.FlagMissingText, scene.QaFlags);
    }

    [Fact]
    public void Build_CustomResolver_UsedForEveryWav()
    {
        var calls = new List<string>();
        var scenes = TimelinePreviewBuilder.Build(
            [new TimelinePreviewInput(TestData.Row(1), "a.wav", DurationHintMs: 1)],
            path => { calls.Add(path); return 222; });

        Assert.Equal(["a.wav"], calls);
        Assert.Equal(222, Assert.Single(scenes).DurationMs);
    }

    [Fact]
    public void Build_ExplicitPauseAfter_SetsSceneStart()
    {
        var scenes = Build(
            new TimelinePreviewInput(TestData.Row(1, "Alice", pauseAfterMs: 1200), null, DurationHintMs: 400),
            new TimelinePreviewInput(TestData.Row(2, "Bob"), null, DurationHintMs: 400));

        Assert.Equal(1600, scenes[1].StartMs);
    }
}
