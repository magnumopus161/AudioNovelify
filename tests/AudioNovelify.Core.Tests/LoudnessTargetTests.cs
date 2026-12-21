using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Core.Tests;

public sealed class LoudnessTargetTests
{
    [Fact]
    public void Audiobook_profile_has_the_agreed_constants()
    {
        Assert.Equal(-18.0, LoudnessTarget.Audiobook.IntegratedLufs);
        Assert.Equal(-2.0, LoudnessTarget.Audiobook.TruePeakDbtp);
        Assert.Equal(10.0, LoudnessTarget.Audiobook.LoudnessRangeLu);
        Assert.True(LoudnessTarget.Audiobook.IsValid);
    }

    [Fact]
    public void Podcast_profile_has_the_agreed_constants()
    {
        Assert.Equal(-16.0, LoudnessTarget.Podcast.IntegratedLufs);
        Assert.Equal(-1.5, LoudnessTarget.Podcast.TruePeakDbtp);
        Assert.Equal(11.0, LoudnessTarget.Podcast.LoudnessRangeLu);
        Assert.True(LoudnessTarget.Podcast.IsValid);
    }

    [Theory]
    [InlineData(0.0)]      // I must be negative
    [InlineData(18.0)]
    public void Invalid_integrated_lufs_rejected(double lufs)
    {
        Assert.False(new LoudnessTarget(lufs, -2.0, 10.0).IsValid);
    }

    [Theory]
    [InlineData(0.5)]      // TP above 0 dBTP is nonsense
    [InlineData(3.0)]
    public void Positive_true_peak_rejected(double tp)
    {
        Assert.False(new LoudnessTarget(-18.0, tp, 10.0).IsValid);
    }

    [Fact]
    public void Negative_LRA_rejected()
    {
        Assert.False(new LoudnessTarget(-18.0, -2.0, -1.0).IsValid);
    }

    [Fact]
    public void Non_finite_values_rejected()
    {
        Assert.False(new LoudnessTarget(double.NaN, -2.0, 10.0).IsValid);
        Assert.False(new LoudnessTarget(double.PositiveInfinity, -2.0, 10.0).IsValid);
        Assert.False(new LoudnessTarget(-18.0, double.NaN, 10.0).IsValid);
    }

    [Fact]
    public void Filter_args_contain_target_and_measured_values_as_strings()
    {
        var args = LoudnessNormalizer.BuildFilterArgs(
            LoudnessTarget.Audiobook,
            new LoudnessMeasurement(-23.1, -5.9, 8.4));

        Assert.Equal("-18", args["I"]);
        Assert.Equal("-2", args["TP"]);
        Assert.Equal("10", args["LRA"]);
        Assert.Equal("-23.1", args["measured_I"]);
        Assert.Equal("-5.9", args["measured_TP"]);
        Assert.Equal("8.4", args["measured_LRA"]);
        Assert.Equal("true", args["linear"]);
    }

    [Fact]
    public void Filter_string_uses_ffmpeg_loudnorm_format()
    {
        var filter = LoudnessNormalizer.BuildFilterString(
            LoudnessTarget.Podcast,
            new LoudnessMeasurement(-19.0, -4.0, 9.0));

        Assert.Equal(
            "loudnorm=I=-16:TP=-1.5:LRA=11:measured_I=-19:measured_TP=-4:measured_LRA=9:linear=true",
            filter);
    }

    [Fact]
    public void Whole_numbers_have_no_trailing_zero_clutter()
    {
        var filter = LoudnessNormalizer.BuildFilterString(
            LoudnessTarget.Audiobook,
            new LoudnessMeasurement(-23.0, -6.0, 8.0));

        Assert.Contains("measured_I=-23:", filter, StringComparison.Ordinal);
        Assert.DoesNotContain("-23.0", filter, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_target_throws()
    {
        Assert.Throws<ArgumentException>(() =>
            LoudnessNormalizer.BuildFilterArgs(
                new LoudnessTarget(-18.0, 1.0, 10.0),
                new LoudnessMeasurement(-20, -5, 8)));
    }

    [Fact]
    public void Invalid_measurement_throws()
    {
        Assert.Throws<ArgumentException>(() =>
            LoudnessNormalizer.BuildFilterArgs(
                LoudnessTarget.Audiobook,
                new LoudnessMeasurement(double.NaN, -5, 8)));
    }

    [Fact]
    public void Null_arguments_throw()
    {
        Assert.Throws<ArgumentNullException>(() =>
            LoudnessNormalizer.BuildFilterArgs(null!, new LoudnessMeasurement(-20, -5, 8)));
        Assert.Throws<ArgumentNullException>(() =>
            LoudnessNormalizer.BuildFilterArgs(LoudnessTarget.Audiobook, null!));
    }
}