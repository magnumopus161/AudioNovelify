using AudioNovelify.Core;
using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.UI.Tests;

public class WorkflowTests
{
    private static readonly CharacterVoiceProfile[] Cast =
    [
        new("NARRATOR", "af_heart"),
        new("Lan", "am_adam"),
        new("Co Lan", "", AliasOf: "Lan"),
        new("Minh", "", ReferenceWavPath: "minh.wav"),
        new("Guard", ""),
    ];

    [Fact]
    public void Alias_and_reference_wav_count_as_a_voice()
    {
        var missing = Workflow.UnvoicedSpeakers(["NARRATOR", "Co Lan", "Minh", "Guard", "guard", "Stranger"], Cast);

        Assert.Equal(["Guard", "Stranger"], missing);
    }

    [Fact]
    public void Project_without_script_has_nothing_reviewed_or_rendered()
    {
        var steps = Workflow.Steps(true, [], Cast);

        Assert.Equal([true, false, false, false, false], steps.Select(s => s.Done));
        Assert.Equal("Generate script", Assert.Single(steps, s => s.IsNext).Title);
    }

    [Fact]
    public void Unvoiced_speaker_makes_review_the_next_step()
    {
        var steps = Workflow.Steps(true, [("Guard", "pending"), ("Lan", "done")], Cast);

        Assert.Equal("Review characters", Assert.Single(steps, s => s.IsNext).Title);
        Assert.Equal("1 without a voice", steps[2].State);
        Assert.Equal("1 of 2 rendered", steps[3].State);
    }

    [Fact]
    public void All_rendered_points_to_export()
    {
        var steps = Workflow.Steps(true, [("Lan", "done")], Cast);

        Assert.Equal("Export", Assert.Single(steps, s => s.IsNext).Title);
        Assert.Equal(["script", "script", "voices", "editor", "result"], steps.Select(s => s.Page));
    }
}
