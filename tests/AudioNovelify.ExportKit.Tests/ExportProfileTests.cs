using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.ExportKit.Tests;

public class ExportProfileTests
{
    private static readonly DateTimeOffset Stamp = new(2026, 12, 22, 10, 30, 0, TimeSpan.Zero);

    private static ExportProfile Profile(string template = ExportProfile.DefaultNamingTemplate) => new()
    {
        Name = "test",
        Targets = [ExportTarget.Video],
        NamingTemplate = template,
    };

    [Fact]
    public void DefaultTemplate_RendersProjectDateKind()
    {
        var name = Profile().ResolveFileName("My Novel", ExportTarget.Video, Stamp);
        Assert.Equal("My Novel-20261222-video", name);
    }

    [Theory]
    [InlineData(ExportTarget.AudioOnly, "audio")]
    [InlineData(ExportTarget.AudioWithBgm, "audio-bgm")]
    [InlineData(ExportTarget.Video, "video")]
    [InlineData(ExportTarget.Subtitles, "subtitles")]
    [InlineData(ExportTarget.M4b, "m4b")]
    [InlineData(ExportTarget.Podcast, "podcast")]
    public void KindTokens_MapToSlugs(ExportTarget target, string expectedSlug)
    {
        var name = Profile().ResolveFileName("P", target, Stamp);
        Assert.EndsWith("-" + expectedSlug, name, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveFileName_UsesUtcDateNotLocal()
    {
        // 23:30 on 2026-12-22 in UTC+2 is still 2026-12-22 UTC; pick a stamp whose
        // UTC day differs from a +14 local day to prove UTC formatting.
        var stamp = new DateTimeOffset(2026, 12, 22, 23, 30, 0, TimeSpan.Zero);
        var name = Profile().ResolveFileName("P", ExportTarget.Video, stamp);
        Assert.Equal("P-20261222-video", name);
    }

    [Fact]
    public void ResolveFileName_SanitizesInvalidCharacters()
    {
        var name = Profile().ResolveFileName("a:b/c\\d", ExportTarget.Video, Stamp);
        Assert.Equal("a_b_c_d-20261222-video", name);
    }

    [Fact]
    public void ResolveFileName_RejectsTemplateWithoutSupportedTokens()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => Profile("static-name").ResolveFileName("P", ExportTarget.Video, Stamp));
        Assert.Contains("template", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveFileName_RejectsBlankProject()
    {
        Assert.Throws<ArgumentException>(() => Profile().ResolveFileName("  ", ExportTarget.Video, Stamp));
    }

    [Fact]
    public void CustomTemplate_ProjectAndDateOnly()
    {
        var name = Profile("{project}-{yyyyMMdd}").ResolveFileName("Novel", ExportTarget.M4b, Stamp);
        Assert.Equal("Novel-20261222", name);
    }

    [Fact]
    public void QualityPresets_AreValidAndCarryLoudnessTargets()
    {
        Assert.True(ExportQuality.Audiobook.IsValid);
        Assert.True(ExportQuality.Podcast.IsValid);
        Assert.Equal(LoudnessTarget.Audiobook, ExportQuality.Audiobook.Loudness);
        Assert.Equal(LoudnessTarget.Podcast, ExportQuality.Podcast.Loudness);
        Assert.Equal(-16.0, ExportQuality.Podcast.Loudness.IntegratedLufs);
        Assert.Equal(-18.0, ExportQuality.Audiobook.Loudness.IntegratedLufs);
    }

    [Fact]
    public void Quality_IsValidRejectsNegativeBitrate()
    {
        var bad = new ExportQuality(-1, 44100, LoudnessTarget.Podcast);
        Assert.False(bad.IsValid);
    }

    [Fact]
    public void Profile_DefaultsToSourceQualityAndDefaultTemplate()
    {
        var profile = new ExportProfile { Name = "n", Targets = [ExportTarget.Video] };
        Assert.Equal(ExportProfile.DefaultNamingTemplate, profile.NamingTemplate);
        Assert.Equal(0, profile.Quality.BitrateKbps);
        Assert.Equal(0, profile.Quality.SampleRateHz);
    }
}