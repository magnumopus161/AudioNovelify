using AudioNovelify.VisualExport;
using Xunit;

namespace AudioNovelify.VisualExport.Tests;

public class SceneTimelineBuilderTests
{
    private static SceneInput Scene(string path, int start, int dur, string? speaker = null, string text = "line") =>
        new(text, path, start, dur, speaker);

    [Fact]
    public void Empty_input_returns_empty()
    {
        Assert.Empty(SceneTimelineBuilder.Build(Array.Empty<SceneInput>()));
    }

    [Fact]
    public void Sorts_by_start_time()
    {
        var result = SceneTimelineBuilder.Build(new[]
        {
            Scene("b.png", 5000, 2000),
            Scene("a.png", 0, 2000),
            Scene("c.png", 9000, 2000),
        });
        Assert.Equal(new[] { "a.png", "b.png", "c.png" }, result.Select(s => s.ImagePath));
    }

    [Fact]
    public void Sub_frame_duration_is_raised_to_one_frame()
    {
        var result = SceneTimelineBuilder.Build(new[] { Scene("a.png", 0, 10) });
        Assert.Equal(SceneTimelineBuilder.MinDurationMs, result[0].DurationMs);
        Assert.Equal(34, SceneTimelineBuilder.MinDurationMs); // ceil(1000/30)
    }

    [Fact]
    public void Exact_one_frame_duration_is_kept()
    {
        var result = SceneTimelineBuilder.Build(new[] { Scene("a.png", 0, SceneTimelineBuilder.MinDurationMs) });
        Assert.Equal(SceneTimelineBuilder.MinDurationMs, result[0].DurationMs);
    }

    [Fact]
    public void Zero_or_negative_duration_rejected()
    {
        Assert.Throws<ArgumentException>(() => SceneTimelineBuilder.Build(new[] { Scene("a.png", 0, 0) }));
        Assert.Throws<ArgumentException>(() => SceneTimelineBuilder.Build(new[] { Scene("a.png", 0, -5) }));
    }

    [Fact]
    public void Negative_start_rejected()
    {
        Assert.Throws<ArgumentException>(() => SceneTimelineBuilder.Build(new[] { Scene("a.png", -1, 100) }));
    }

    [Fact]
    public void Empty_path_or_text_rejected()
    {
        Assert.Throws<ArgumentException>(() => SceneTimelineBuilder.Build(new[] { new SceneInput("t", "", 0, 100, null) }));
        Assert.Throws<ArgumentException>(() => SceneTimelineBuilder.Build(new[] { new SceneInput("", "a.png", 0, 100, null) }));
    }

    [Fact]
    public void Consecutive_same_image_scenes_are_merged()
    {
        var result = SceneTimelineBuilder.Build(new[]
        {
            Scene("a.png", 0, 2000, "Aoi", "one"),
            Scene("a.png", 2000, 3000, "Aoi", "two"),
        });
        var single = Assert.Single(result);
        Assert.Equal(5000, single.DurationMs);
        Assert.Equal("one\ntwo", single.Text);
    }

    [Fact]
    public void Merge_is_case_insensitive_and_trims_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var result = SceneTimelineBuilder.Build(new[]
        {
            Scene("A.png", 0, 1000),
            Scene(" a.png ", 1000, 1000),
        });
        Assert.Single(result);
    }

    [Fact]
    public void Same_image_not_contiguous_is_not_merged()
    {
        var result = SceneTimelineBuilder.Build(new[]
        {
            Scene("a.png", 0, 1000),
            Scene("b.png", 1000, 1000),
            Scene("a.png", 2000, 1000),
        });
        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void Same_image_with_gap_is_not_merged()
    {
        var result = SceneTimelineBuilder.Build(new[]
        {
            Scene("a.png", 0, 1000),
            Scene("a.png", 1500, 1000), // 500ms gap: not contiguous
        });
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void TotalDurationMs_accounts_for_first_start()
    {
        var result = SceneTimelineBuilder.Build(new[]
        {
            Scene("a.png", 500, 1000),
            Scene("b.png", 1500, 2000),
        });
        Assert.Equal(3500, SceneTimelineBuilder.TotalDurationMs(result));
    }

    [Fact]
    public void Concat_file_format_has_duration_then_repeated_first_entry()
    {
        var result = SceneTimelineBuilder.Build(new[]
        {
            Scene("a.png", 0, 2000),
            Scene("b.png", 2000, 3500),
        });
        var content = SceneTimelineBuilder.BuildConcatFileContent(result);
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Paths are emitted absolute+normalized, so match on suffix.
        Assert.Contains(lines, l => l.StartsWith("file '") && l.EndsWith("/a.png'"));
        Assert.Contains(lines, l => l.StartsWith("file '") && l.EndsWith("/b.png'"));
        Assert.Contains("duration 2.000", lines);
        Assert.Contains("duration 3.500", lines);
        // Last entry repeats the FIRST file (concat demuxer requirement).
        Assert.Equal(lines[^1], lines[0]);
        // No trailing duration after the repeated entry.
        Assert.True(lines.Length == 5);
    }

    [Fact]
    public void Concat_file_uses_invariant_culture_decimals()
    {
        var result = SceneTimelineBuilder.Build(new[] { Scene("a.png", 0, 1234) });
        var content = SceneTimelineBuilder.BuildConcatFileContent(result);
        Assert.Contains("duration 1.234", content);
    }

    [Fact]
    public void Concat_file_empty_segments_rejected()
    {
        Assert.Throws<ArgumentException>(() =>
            SceneTimelineBuilder.BuildConcatFileContent(Array.Empty<SceneSegment>()));
    }
}