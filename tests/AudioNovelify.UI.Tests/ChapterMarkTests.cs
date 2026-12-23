using AudioNovelify.Core;
using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.UI.Tests;

public sealed class ChapterMarkTests
{
    private static ScriptChunk Chunk(int id) => new(id, "A", "text", "neutral", 0.5, "", "done", 0);

    [Fact]
    public void Each_chapter_starts_after_the_audio_before_it()
    {
        var marks = SrtExportPlanner.PlanChapters([Chunk(1), Chunk(2), Chunk(3)], [1000, 2000, 500], [0, 0, 1], "Book");

        Assert.Equal(["Chapter 1", "Chapter 2"], marks.Select(m => m.Title));
        Assert.Equal(TimeSpan.Zero, marks[0].Start);
        Assert.True(marks[1].Start >= TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void Unchaptered_script_gets_one_mark() =>
        Assert.Equal("Book", Assert.Single(SrtExportPlanner.PlanChapters([Chunk(1), Chunk(2)], [10, 10], [null, null], "Book")).Title);
}
