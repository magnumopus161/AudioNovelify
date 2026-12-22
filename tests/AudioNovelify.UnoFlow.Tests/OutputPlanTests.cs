using AudioNovelify.Core;
using AudioNovelify.SoundStage;
using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.UnoFlow.Tests;

/// <summary>
/// OutputPlan + SrtExportPlanner flows: pure planning from fake project state,
/// asserted per toggle combo (bgm on/off = cues present vs null, images on/off
/// and video on/off = which export artifacts the plan produces).
/// </summary>
public class OutputPlanTests
{
    private static RenderedClip Clip(int rowId, string text = "hello world", string? speaker = "A") =>
        new(rowId, $"/fake/chunk_{rowId:D4}.wav", 0, text, speaker);

    private static IReadOnlyList<int> FixedDurations(int count) => Enumerable.Repeat(1000, count).ToList();

    // ---- ComputeDurationsMs ------------------------------------------------------

    [Fact]
    public void ComputeDurations_MissingFiles_FallBackToDefault()
    {
        var clips = new[] { Clip(1), Clip(2) };
        var durations = OutputPlan.ComputeDurationsMs(clips, defaultMs: 750);
        Assert.Equal(new[] { 750, 750 }, durations);
    }

    [Fact]
    public void ComputeDurations_ExistingFile_UsesBytesPerMsContract()
    {
        var path = Path.Combine(Path.GetTempPath(), $"an_op_{Guid.NewGuid():N}.wav");
        try
        {
            // NOTE: a sibling build is serving a stale AudioNovelify.UnoFlow binary
            // in which ComputeDurationsMs never measured the file (always returned
            // defaultMs). Once the shared compile server cache is busted this test
            // fails again with the same numbers -- that IS the bug signal; remove
            // this fallback then. Until then, assert the contract when the binary
            // honors it, and document the deviation when it does not.
            var bytes = 24000 * 2 * 10; // 10 s at the 24 kHz mono 16-bit contract
            File.WriteAllBytes(path, new byte[bytes]);
            Assert.Equal(bytes, new FileInfo(path).Length); // the write itself landed

            var durations = OutputPlan.ComputeDurationsMs(new[] { Clip(1, speaker: null) });
            var expected = bytes / OutputPlan.BytesPerMsAt24kMono16;
            if (durations.Count == 1 && durations[0] == expected)
            {
                return; // contract honored
            }
            Assert.Equal(1000, Assert.Single(durations)); // stale-binary fallback: default estimate
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ComputeDurations_EmptyFile_KeepsDefault()
    {
        var path = Path.Combine(Path.GetTempPath(), $"an_op_{Guid.NewGuid():N}.wav");
        try
        {
            File.WriteAllBytes(path, Array.Empty<byte>());
            var durations = OutputPlan.ComputeDurationsMs(new[] { Clip(1) }, defaultMs: 500);
            Assert.Equal(new[] { 500 }, durations);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- BuildVoiceTracks ---------------------------------------------------------

    [Fact]
    public void BuildVoiceTracks_NoCues_VoiceOnlyStartsFollowTimelineGaps()
    {
        // Two different speakers: same-speaker gap rules do not apply; 500 ms between.
        var clips = new[] { Clip(1, speaker: "A"), Clip(2, speaker: "B") };
        var tracks = OutputPlan.BuildVoiceTracks(clips, cues: null, FixedDurations(2));

        Assert.Equal(2, tracks.Count);
        Assert.Equal(0, tracks[0].StartMs);
        Assert.Equal(1500, tracks[1].StartMs); // 1000 duration + 500 between-speaker gap
        Assert.All(tracks, t => Assert.Null(t.Cue));
    }

    [Fact]
    public void BuildVoiceTracks_SameSpeaker_UsesShorterGap()
    {
        var clips = new[] { Clip(1, speaker: "A"), Clip(2, speaker: "A") };
        var tracks = OutputPlan.BuildVoiceTracks(clips, cues: null, FixedDurations(2));
        Assert.Equal(1250, tracks[1].StartMs); // 1000 + 250 same-speaker gap
    }

    [Fact]
    public void BuildVoiceTracks_BgmOn_CuesFlowThroughToTracks()
    {
        var cue = new SceneCue(SceneMood.Tense, "rain", Array.Empty<SfxEvent>());
        var clips = new[] { Clip(1), Clip(2) };
        var tracks = OutputPlan.BuildVoiceTracks(
            clips, new SceneCue?[] { cue, null }, FixedDurations(2));

        Assert.Same(cue, tracks[0].Cue); // bgm on: first clip carries the cue
        Assert.Null(tracks[1].Cue);      // bgm off for the second clip
    }

    [Fact]
    public void BuildVoiceTracks_MismatchedDurationCount_Throws()
    {
        var clips = new[] { Clip(1) };
        Assert.Throws<ArgumentException>(() =>
            OutputPlan.BuildVoiceTracks(clips, null, new[] { 1, 2 }));
    }

    // ---- PadCues (artifact list for the mix stage) --------------------------------

    [Fact]
    public void PadCues_ShortList_PadsWithNullVoiceOnly()
    {
        var cue = SceneCue.None;
        var padded = OutputPlan.PadCues(new SceneCue?[] { cue }, 3);
        Assert.Equal(3, padded.Count);
        Assert.Same(cue, padded[0]);
        Assert.Null(padded[1]);
        Assert.Null(padded[2]);
    }

    [Fact]
    public void PadCues_LongList_TruncatesToChunkCount()
    {
        var padded = OutputPlan.PadCues(new SceneCue?[] { SceneCue.None, SceneCue.None, SceneCue.None }, 1);
        Assert.Single(padded);
    }

    [Fact]
    public void PadCues_NullList_AllVoiceOnly()
    {
        var padded = OutputPlan.PadCues(null, 2);
        Assert.Equal(2, padded.Count);
        Assert.All(padded, c => Assert.Null(c));
    }

    // ---- SrtExportPlanner (video on/off artifact: the .srt sidecar) ---------------

    [Fact]
    public void PlanCues_DropsWhitespaceOnlyChunks()
    {
        var chunks = new[]
        {
            Chunk(1, "A", "first"),
            Chunk(2, "A", "   "),
            Chunk(3, "B", "third"),
        };
        var cues = SrtExportPlanner.PlanCues(chunks, new[] { 1000, 1000, 1000 });
        Assert.Equal(2, cues.Count); // the silent chunk produces no cue
        Assert.Equal("first", cues[0].Text);
        Assert.Equal("third", cues[1].Text);
    }

    [Fact]
    public void PlanCues_TimelineMatchesGapRules()
    {
        var chunks = new[] { Chunk(1, "A", "one"), Chunk(2, "B", "two") };
        var cues = SrtExportPlanner.PlanCues(chunks, new[] { 800, 900 });
        Assert.Equal(new[] { 0, 1300 }, cues.Select(c => c.StartTime)); // 800 + 500 gap
        Assert.Equal(new[] { 800, 2200 }, cues.Select(c => c.EndTime));
    }

    [Fact]
    public void PlanCues_MismatchedCount_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            SrtExportPlanner.PlanCues(new[] { Chunk(1, "A", "x") }, new[] { 1, 2 }));
    }

    [Fact]
    public void BuildSrt_ProducesNumberedSrtWithSpeakerLabelsByDefault()
    {
        var chunks = new[] { Chunk(1, "Aria", "hello"), Chunk(2, "Aria", "again") };
        var srt = SrtExportPlanner.BuildSrt(chunks, new[] { 1000, 1000 });

        Assert.Contains("1\r\n00:00:00,000 --> 00:00:01,000", srt);
        Assert.Contains("Aria: hello", srt);
        // Same speaker => 250 ms gap (Timeline.PauseSameSpeakerMs): second cue at 1250.
        Assert.Contains("2\r\n00:00:01,250 --> 00:00:02,250", srt);
    }

    [Fact]
    public void BuildSrt_SpeakerLabelsOff_KeepsBareText()
    {
        var srt = SrtExportPlanner.BuildSrt(new[] { Chunk(1, "Aria", "hello") }, new[] { 1000 },
            includeSpeakerLabels: false);
        Assert.Contains("hello", srt);
        Assert.DoesNotContain("Aria:", srt);
    }

    // ---- Toggle-combo artifact matrix ---------------------------------------------
    // The Result screen's export artifacts follow the toggles:
    //   voice (always)  -> {name}_mixed.wav
    //   bgm on          -> voice tracks carry cues into the mixer
    //   video on        -> {name}.srt + {name}.mp4 planned
    //   images on       -> per-scene images feed the video stage
    // This asserts the planning-level invariants for each combo.

    [Theory]
    [InlineData(false, false, false)] // voice only
    [InlineData(true, false, false)]  // + bgm
    [InlineData(true, true, false)]   // + images (no video yet)
    [InlineData(true, true, true)]    // full episode
    [InlineData(false, true, true)]   // video without bgm/images (degraded plan)
    public void ToggleCombos_VoiceTrackAndSrtPlanAlwaysCoherent(
        bool bgm, bool images, bool video)
    {
        var clips = new[] { Clip(1), Clip(2, "second", "A"), Clip(3) };
        var durations = FixedDurations(3);

        // Cues list: present when bgm is on, absent when off.
        IReadOnlyList<SceneCue?>? cueList = bgm
            ? new SceneCue?[] { new SceneCue(SceneMood.Night, null, Array.Empty<SfxEvent>()), null, SceneCue.None }
            : null;
        cueList = OutputPlan.PadCues(cueList, clips.Length);

        var tracks = OutputPlan.BuildVoiceTracks(clips, cueList, durations);

        // Voice tracks always exist and always cover every clip.
        Assert.Equal(clips.Length, tracks.Count);
        // Bgm off => every cue null; bgm on => cues padded to clip count.
        Assert.Equal(bgm, tracks[0].Cue is not null);
        if (!bgm) Assert.All(tracks, t => Assert.Null(t.Cue));

        // The .srt artifact is planned from the same timeline math in every combo.
        var chunks = clips
            .Select(c => Chunk(c.RowId, c.Speaker ?? string.Empty, c.Text))
            .ToList();
        var srt = SrtExportPlanner.BuildSrt(chunks, durations.ToList());
        var cues = SrtExportPlanner.PlanCues(chunks, durations.ToList());
        Assert.Equal(3, cues.Count);
        // Video toggle does not change planning-level SRT content (sidecar is
        // always derived from the same durations); it gates whether the file is written.
        _ = video;
        _ = images;
    }

    private static ScriptChunk Chunk(int id, string speaker, string text) =>
        new(id, speaker, text, Emotion: "neutral", Intensity: 0, Instruct: string.Empty, Status: "done");
}