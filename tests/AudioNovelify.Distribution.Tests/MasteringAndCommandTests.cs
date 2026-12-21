using AudioNovelify.Core;
using AudioNovelify.Distribution;
using Xunit;

namespace AudioNovelify.Distribution.Tests;

public class MasteringProfileTests
{
    [Fact]
    public void DefaultTarget_IsCorePodcastProfile()
    {
        // Reuses Core.LoudnessTarget.Podcast (-16 LUFS) — the shared roadmap decision.
        var target = MasteringProfile.DefaultTarget;
        Assert.Equal(LoudnessTarget.Podcast, target);
        Assert.Equal(-16.0, target.IntegratedLufs);
    }

    [Fact]
    public void BuildMeasureArgs_UsesPrintFormatJsonAndTargetValues()
    {
        var args = MasteringProfile.BuildMeasureArgs("ffmpeg", "in.wav");
        var joined = string.Join(' ', args);
        Assert.Equal("ffmpeg", args[0]);
        Assert.Contains("-af", args);
        var filter = args[args.ToList().IndexOf("-af") + 1];
        Assert.Contains("loudnorm=I=-16:TP=-1.5:LRA=11:print_format=json", filter, StringComparison.Ordinal);
        Assert.Contains("-f null", joined, StringComparison.Ordinal);
        Assert.Equal("-", args[^1]);
    }

    [Fact]
    public void BuildMeasureArgs_RejectsInvalidTarget()
    {
        var bad = new LoudnessTarget(5.0, -1.5, 11.0); // I must be negative
        Assert.Throws<ArgumentException>(() => MasteringProfile.BuildMeasureArgs("ffmpeg", "in.wav", bad));
    }

    [Fact]
    public void BuildApplyArgs_FeedsMeasuredValuesBackLinearSafe()
    {
        var measured = new LoudnessMeasurement(-23.1, -5.9, 8.4);
        var args = MasteringProfile.BuildApplyArgs("ffmpeg", "in.wav", "out.mp3", measured);

        var filterIndex = args.ToList().IndexOf("-af");
        Assert.True(filterIndex >= 0);
        var filter = args[filterIndex + 1];

        // Same convention as Core's LoudnessNormalizer (which Infrastructure also uses).
        Assert.Equal(
            LoudnessNormalizer.BuildFilterString(LoudnessTarget.Podcast, measured),
            filter);
        Assert.Contains("measured_I=-23.1", filter, StringComparison.Ordinal);
        Assert.Contains("measured_TP=-5.9", filter, StringComparison.Ordinal);
        Assert.Contains("measured_LRA=8.4", filter, StringComparison.Ordinal);
        Assert.Contains("linear=true", filter, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildApplyArgs_Encodes44100StereoCbrMp3()
    {
        var measured = new LoudnessMeasurement(-23.1, -5.9, 8.4);
        var args = MasteringProfile.BuildApplyArgs("ffmpeg", "in.wav", "out.mp3", measured);

        Assert.Contains("libmp3lame", args);
        var bIndex = args.ToList().IndexOf("-b:a");
        Assert.Equal("160k", args[bIndex + 1]);
        var arIndex = args.ToList().IndexOf("-ar");
        Assert.Equal("44100", args[arIndex + 1]);
        var acIndex = args.ToList().IndexOf("-ac");
        Assert.Equal("2", args[acIndex + 1]);
        Assert.Equal("out.mp3", args[^1]);
    }

    [Fact]
    public void BuildApplyArgs_AddsId3TagsWhenProvided()
    {
        var measured = new LoudnessMeasurement(-23.1, -5.9, 8.4);
        var args = MasteringProfile.BuildApplyArgs(
            "ffmpeg", "in.wav", "out.mp3", measured,
            title: "Ep 3", artist: "Cafe Between Worlds", album: "Cafe Between Worlds", episodeNumber: 3);

        Assert.Contains("title=Ep 3", args);
        Assert.Contains("artist=Cafe Between Worlds", args);
        Assert.Contains("album=Cafe Between Worlds", args);
        Assert.Contains("track=3/0", args);
    }

    [Fact]
    public void BuildApplyArgs_OmitsTagsWhenNotProvided()
    {
        var measured = new LoudnessMeasurement(-23.1, -5.9, 8.4);
        var args = MasteringProfile.BuildApplyArgs("ffmpeg", "in.wav", "out.mp3", measured);
        Assert.DoesNotContain("title=Ep 3", args);
        Assert.DoesNotContain(args, a => a.StartsWith("track=", StringComparison.Ordinal));
    }
}

public class PodcastCommandTests
{
    [Fact]
    public void BuildMp3EncodeArgs_CarriesAllFourId3Tags()
    {
        var args = PodcastFfmpegCommands.BuildMp3EncodeArgs(
            "ffmpeg", "master.wav", "ep03.mp3",
            title: "The Door That Wasn't There",
            artist: "Cafe Between Worlds",
            album: "Cafe Between Worlds",
            episodeNumber: 3);

        Assert.Contains("title=The Door That Wasn't There", args);
        Assert.Contains("artist=Cafe Between Worlds", args);
        Assert.Contains("album=Cafe Between Worlds", args);
        Assert.Contains("track=3/0", args);
        Assert.Contains("libmp3lame", args);
        Assert.Equal("ep03.mp3", args[^1]);
    }

    [Fact]
    public void BuildMp3EncodeArgs_RejectsBadInputs()
    {
        Assert.Throws<ArgumentException>(() => PodcastFfmpegCommands.BuildMp3EncodeArgs(
            "ffmpeg", "in.wav", "out.mp3", " ", "a", "b", 1)); // empty title
        Assert.Throws<ArgumentException>(() => PodcastFfmpegCommands.BuildMp3EncodeArgs(
            "ffmpeg", "in.wav", "out.mp3", "t", "a", "b", 0)); // episode 0
        Assert.Throws<ArgumentOutOfRangeException>(() => PodcastFfmpegCommands.BuildMp3EncodeArgs(
            "ffmpeg", "in.wav", "out.mp3", "t", "a", "b", 1, bitrateKbps: 999));
    }

    [Fact]
    public void BuildSolidColorCoverArgs_Is3000SquareJpeg()
    {
        var args = PodcastFfmpegCommands.BuildSolidColorCoverArgs("ffmpeg", "cover.jpg");
        Assert.Contains("lavfi", args);
        var inputIndex = args.ToList().IndexOf("-i");
        Assert.Equal("color=c=#1a1a2e:s=3000x3000", args[inputIndex + 1]);
        Assert.Equal("cover.jpg", args[^1]);
    }

    [Fact]
    public void BuildSolidColorCoverArgs_RejectsMalformedColor()
    {
        Assert.Throws<ArgumentException>(() =>
            PodcastFfmpegCommands.BuildSolidColorCoverArgs("ffmpeg", "cover.jpg", colorHex: "red"));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PodcastFfmpegCommands.BuildSolidColorCoverArgs("ffmpeg", "cover.jpg", size: 10));
    }

    [Fact]
    public void BuildCoverArtFromImageArgs_ScalesAndPadsTo3000()
    {
        var args = PodcastFfmpegCommands.BuildCoverArtFromImageArgs("ffmpeg", "scene.png", "cover.jpg");
        var vfIndex = args.ToList().IndexOf("-vf");
        Assert.Contains("scale=3000:3000", args[vfIndex + 1], StringComparison.Ordinal);
        Assert.Contains("pad=3000:3000", args[vfIndex + 1], StringComparison.Ordinal);
        Assert.Equal("cover.jpg", args[^1]);
    }
}

public class LoudnormJsonParseTests
{
    // Realistic ffmpeg loudnorm measure-pass stderr (log lines + JSON block).
    private const string SampleStderr = """
        [Parsed_loudnorm_0 @ 000001c0] Input integrated loudness: -23.1 LUFS
        [Parsed_loudnorm_0 @ 000001c0] Input threshold: -33.1 LUFS
        {
                "input_i" : "-23.10",
                "input_tp" : "-5.90",
                "input_lra" : "8.40",
                "input_thresh" : "-33.10",
                "output_i" : "-16.00",
                "output_tp" : "-1.50",
                "output_lra" : "11.0",
                "output_thresh" : "-26.00",
                "normalization_type" : "dynamic",
                "target_offset" : "0.30"
        }
        """;

    [Fact]
    public void ParseLoudnormJson_ReadsStringValuedMeasurements()
    {
        var parsed = PodcastProfile.ParseLoudnormJson(SampleStderr);
        Assert.Equal(-23.10, parsed.InputI, 3);
        Assert.Equal(-5.90, parsed.InputTp, 3);
        Assert.Equal(8.40, parsed.InputLra, 3);
        Assert.Contains("input_i", parsed.RawJson, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseLoudnormJson_ThrowsOnMissingJson()
    {
        Assert.Throws<InvalidDataException>(() => PodcastProfile.ParseLoudnormJson("no json here"));
    }

    [Fact]
    public void ParseLoudnormJson_ThrowsOnIncompleteJson()
    {
        Assert.Throws<InvalidDataException>(() =>
            PodcastProfile.ParseLoudnormJson("{ \"foo\" : 1 }"));
    }
}