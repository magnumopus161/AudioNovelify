using Xunit;

namespace AudioNovelify.AnnotationStudio.Tests;

public class SceneSummaryAccumulatorTests
{
    private static SceneAnnotation Annotation(
        string summary,
        string[]? characters = null,
        IReadOnlyList<SceneChunk>? chunks = null) =>
        new(
            SectionIndex: 0,
            Chunks: chunks ?? [new SceneChunk("NARRATOR", "Some text.", "neutral", 0.5, "", null, null)],
            Scene: characters is null
                ? null
                : new SceneMeta("mood", "ambience", "location", characters, null),
            Summary: summary);

    [Fact]
    public void Absorb_Sets_Previous_Summary_And_Counts_Scenes()
    {
        var acc = new SceneSummaryAccumulator();
        Assert.Null(acc.PreviousSceneSummary);
        Assert.Equal(0, acc.SceneCount);

        acc.Absorb(Annotation("Minh left the rooftop."));
        Assert.Equal("Minh left the rooftop.", acc.PreviousSceneSummary);
        Assert.Equal(1, acc.SceneCount);

        acc.Absorb(Annotation("Lan followed him."));
        Assert.Equal("Lan followed him.", acc.PreviousSceneSummary);
        Assert.Equal(2, acc.SceneCount);
        Assert.Contains("Scene 1:", acc.StorySoFar);
        Assert.Contains("Scene 2:", acc.StorySoFar);
    }

    [Fact]
    public void Absorb_Collects_Known_Characters_Case_Insensitively()
    {
        var acc = new SceneSummaryAccumulator();
        acc.Absorb(Annotation("s1", ["Minh", "Lan"]));
        acc.Absorb(Annotation("s2", ["minh", "Huy"]));

        Assert.True(acc.KnownCharacters.Contains("Minh"));
        Assert.True(acc.KnownCharacters.Contains("minh")); // same name, different case
        Assert.True(acc.KnownCharacters.Contains("Huy"));
        Assert.Equal(3, acc.KnownCharacters.Count);
    }

    [Fact]
    public void Absorb_Synthesizes_Summary_When_Missing()
    {
        var acc = new SceneSummaryAccumulator();
        var chunks = new[] { new SceneChunk("NARRATOR", "The bell rang. Students flooded the yard.", "neutral", 0.5, "", null, null) };
        acc.Absorb(Annotation("", chunks: chunks));

        Assert.Equal("The bell rang. ...", acc.PreviousSceneSummary);
    }

    [Fact]
    public void Absorb_Synthesizes_Summary_With_Fallback_Text()
    {
        var acc = new SceneSummaryAccumulator();
        acc.Absorb(Annotation(""), sceneTextFallback: "Rain fell on the tin roof.");
        Assert.Equal("Rain fell on the tin roof.", acc.PreviousSceneSummary);
    }

    [Fact]
    public void Previous_Summary_Is_Capped()
    {
        var acc = new SceneSummaryAccumulator();
        acc.Absorb(Annotation(new string('x', 2000)));
        Assert.True(acc.PreviousSceneSummary!.Length <= SceneSummaryAccumulator.MaxPreviousSummaryChars);
        Assert.EndsWith("...", acc.PreviousSceneSummary);
    }

    [Fact]
    public void Story_So_Far_Stays_Bounded()
    {
        var acc = new SceneSummaryAccumulator();
        for (var i = 0; i < 20; i++)
            acc.Absorb(Annotation($"Scene {i} summary with some length to it."));

        Assert.True(acc.StorySoFar.Length <= SceneSummaryAccumulator.MaxStorySoFarChars);
        Assert.Equal(20, acc.SceneCount);
    }

    [Fact]
    public void Reset_Clears_State()
    {
        var acc = new SceneSummaryAccumulator();
        acc.Absorb(Annotation("s", ["A"]));
        acc.Reset();

        Assert.Null(acc.PreviousSceneSummary);
        Assert.Equal(0, acc.SceneCount);
        Assert.Empty(acc.KnownCharacters);
        Assert.Equal("", acc.StorySoFar);
    }

    [Fact]
    public void SynthesizeSummary_Handles_Edge_Cases()
    {
        Assert.Equal("(no scene text)", SceneSummaryAccumulator.SynthesizeSummary(""));
        Assert.Equal("(no scene text)", SceneSummaryAccumulator.SynthesizeSummary("   "));
        Assert.Equal("No terminator here", SceneSummaryAccumulator.SynthesizeSummary("No terminator here"));
    }
}