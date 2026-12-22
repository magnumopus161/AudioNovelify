using AudioNovelify.SoundStage;
using AudioNovelify.TimelinePreview;

namespace AudioNovelify.TimelinePreview.Tests;

public class PreviewSvgExporterTests
{
    private static PreviewScene Scene(
        int index, int startMs, int durationMs, string speaker = "Alice",
        SceneMood mood = SceneMood.None) =>
        new(index, startMs, durationMs, speaker, mood,
            HasImage: true, HasAudio: true,
            QaFlags: [], ChunkIds: [index + 1]);

    [Fact]
    public void Export_BasicShape_WellFormedSvgWithOneRectPerScene()
    {
        var svg = PreviewSvgExporter.Export([Scene(0, 0, 1000), Scene(1, 1000, 1000)]);

        Assert.StartsWith("<svg xmlns=\"http://www.w3.org/2000/svg\"", svg);
        Assert.EndsWith("</svg>\n", svg);
        var rectCount = System.Text.RegularExpressions.Regex.Matches(svg, "<rect ").Count;
        // 2 scene rects + 1 background rect.
        Assert.Equal(3, rectCount);
    }

    [Fact]
    public void Export_MoodColors_FillMatchesMood()
    {
        var svg = PreviewSvgExporter.Export([Scene(0, 0, 1000, mood: SceneMood.Battle)]);
        Assert.Contains(PreviewSvgExporter.MoodColor(SceneMood.Battle), svg);
        Assert.DoesNotContain(PreviewSvgExporter.MoodColor(SceneMood.Night), svg);
    }

    [Fact]
    public void Export_SpeakerWithSpecialChars_IsEscaped()
    {
        var svg = PreviewSvgExporter.Export([Scene(0, 0, 1000, speaker: "<A&B \"Co\">")]);

        // No raw <, >, & outside of tags: the name appears only escaped.
        Assert.DoesNotContain("<A&B", svg);
        Assert.Contains("&lt;A&amp;B &quot;Co&quot;&gt;", svg);
        // The only '<' characters are tag openings; verify parseable structure.
        Assert.DoesNotContain("&", svg.Replace("&lt;", "").Replace("&amp;", "")
            .Replace("&quot;", "").Replace("&gt;", "").Replace("&apos;", ""));
    }

    [Fact]
    public void Export_AmpersandApostrophe_EscapedInTooltip()
    {
        var svg = PreviewSvgExporter.Export([Scene(0, 0, 1000, speaker: "O'Brien & Sons")]);
        Assert.Contains("O&apos;Brien &amp; Sons", svg);
    }

    [Fact]
    public void Export_WideScene_ShowsInitials_NarrowSceneOmits()
    {
        var wide = PreviewSvgExporter.Export([Scene(0, 0, 10000, speaker: "Ada Lovelace")]);
        Assert.Contains(">AL</text>", wide);

        // At fit zoom a 1 ms scene is ~1 ms * 960/1000 < 24 px wide; with the
        // 4 px min clamp the label is still omitted.
        var tiny = PreviewSvgExporter.Export(
            [Scene(0, 0, 1000, speaker: "Tiny"), Scene(1, 1000, 1, speaker: "Ada Lovelace")],
            widthPx: 960);
        Assert.Contains(">T</text>", tiny);
        Assert.DoesNotContain(">AL</text>", tiny);

        // A 12 px viewport over the same two scenes leaves the wide scene
        // under the 24 px label threshold.
        var smallSvg = PreviewSvgExporter.Export(
            [Scene(0, 0, 1000, speaker: "Tiny"), Scene(1, 1000, 1, speaker: "Ada Lovelace")],
            widthPx: 12);
        Assert.DoesNotContain(">AL</text>", smallSvg);
        Assert.DoesNotContain(">T</text>", smallSvg);
    }

    [Fact]
    public void Export_EmptySceneList_ValidSvgNoCrash()
    {
        var svg = PreviewSvgExporter.Export([]);
        Assert.StartsWith("<svg", svg);
        Assert.EndsWith("</svg>\n", svg);
        Assert.DoesNotContain("<text", svg);
    }

    [Fact]
    public void Export_InvalidDimensions_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => PreviewSvgExporter.Export([], widthPx: 0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => PreviewSvgExporter.Export([], heightPx: -5));
        Assert.Throws<ArgumentNullException>(
            () => PreviewSvgExporter.Export(null!));
    }

    [Fact]
    public void Export_CultureInvariant_NoCommaDecimals()
    {
        // Force a culture that formats decimals with commas; SVG must not care.
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture =
                new System.Globalization.CultureInfo("de-DE");
            var svg = PreviewSvgExporter.Export([Scene(0, 0, 333)], widthPx: 960);
            // Tooltip text uses the en-space separator, never a decimal comma.
            Assert.DoesNotContain("333,", svg);
            Assert.Contains("(0 ms, 333 ms)", svg);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData("Alice", "A")]
    [InlineData("Ada Lovelace", "AL")]
    [InlineData("Grace Brewster Hopper", "GB")]
    [InlineData("", "?")]
    [InlineData(null, "?")]
    public void Initials_ExtractsUpToTwo(string? speaker, string expected) =>
        Assert.Equal(expected, PreviewSvgExporter.Initials(speaker));

    [Fact]
    public void MoodColor_UnknownMood_FallsBackToNeutral()
    {
        Assert.Equal(
            PreviewSvgExporter.MoodColor(SceneMood.None),
            PreviewSvgExporter.MoodColor((SceneMood)999));
    }

    [Fact]
    public void Export_AllMoods_ProduceDistinctColors()
    {
        var colors = Enum.GetValues<SceneMood>()
            .Select(PreviewSvgExporter.MoodColor)
            .ToList();
        Assert.Equal(colors.Count, colors.Distinct().Count());
    }
}
