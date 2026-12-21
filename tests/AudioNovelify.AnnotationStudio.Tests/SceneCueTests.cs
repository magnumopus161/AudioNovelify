using Xunit;

namespace AudioNovelify.AnnotationStudio.Tests;

public class SceneCueTests
{
    [Fact]
    public void FromAnnotation_Maps_Scene_Block()
    {
        var annotation = new SceneAnnotation(
            SectionIndex: 4,
            Chunks: [],
            Scene: new SceneMeta("tense", "rain", "rooftop", ["Minh", "Lan"], "dusk art hint"),
            Summary: "s");

        var cue = SceneCueInference.FromAnnotation(annotation);

        Assert.NotNull(cue);
        Assert.Equal(4, cue!.SectionIndex);
        Assert.Equal("tense", cue.Mood);
        Assert.Equal("rain", cue.Ambience);
        Assert.Equal("rooftop", cue.Location);
        Assert.Equal(["Minh", "Lan"], cue.Characters);
        Assert.Equal("dusk art hint", cue.ImagePromptHint);
    }

    [Fact]
    public void FromAnnotation_Returns_Null_Without_Scene()
    {
        var annotation = new SceneAnnotation(0, [], null, "summary only");
        Assert.Null(SceneCueInference.FromAnnotation(annotation));
    }

    [Fact]
    public void FromJson_Applies_Defaults()
    {
        var cue = SceneCueInference.FromJson(1, null, null, null, null, null);
        Assert.NotNull(cue);
        Assert.Equal("", cue!.Mood);
        Assert.Empty(cue.Characters);
        Assert.Null(cue.ImagePromptHint);
    }
}