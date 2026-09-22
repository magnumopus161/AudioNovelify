using AudioNovelify.Infrastructure;
using AudioNovelify.UI.ViewModels;
using Xunit;

namespace AudioNovelify.UI.Tests;

public sealed class EditorViewModelTests
{
    [Fact]
    public void DisplayLine_formats_speaker_emotion_and_status()
    {
        var row = new ScriptRow { Id = 1, Speaker = "ELENA", Text = "Ah!", Emotion = "fear", Status = "done" };
        Assert.Equal("[1] ELENA (fear) Ah! — done", EditorViewModel.DisplayLine(row));
    }

    [Fact]
    public void StatusText_maps_error_to_attention_label()
    {
        Assert.Equal("needs attention", EditorViewModel.StatusText("error"));
        Assert.Equal("done", EditorViewModel.StatusText("done"));
    }
}

public sealed class ProgressAggregatorTests
{
    [Fact]
    public void Percent_handles_zero_total()
    {
        Assert.Equal(0, ProgressAggregator.Percent(0, 0));
        Assert.Equal(50, ProgressAggregator.Percent(1, 2));
    }
}
