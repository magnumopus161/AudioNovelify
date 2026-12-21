using AudioNovelify.VisualExport;
using Xunit;

namespace AudioNovelify.VisualExport.Tests;

internal sealed class FakeLocator(string? result) : IFfmpegLocator
{
    public string? FindFfmpeg() => result;
}

public class FfmpegCommandBuilderTests
{
    private static IReadOnlyList<SceneSegment> TwoScenes() => SceneTimelineBuilder.Build(new[]
    {
        new SceneInput("first", "img/a.png", 0, 2000, "Aoi"),
        new SceneInput("second", "img/b.png", 2000, 3000, "Ren"),
    });

    private static VideoExportOptions Opts(string outPath = "out.mp4") =>
        new(outPath) { BubbleFontPath = @"C:\Fonts\NotoSans.ttf" };

    [Fact]
    public void Missing_ffmpeg_throws_clear_error()
    {
        var ex = Assert.Throws<FfmpegNotFoundException>(() =>
            FfmpegCommandBuilder.BuildSlideshowCommand(
                TwoScenes(), "merged.wav", "list.txt", Opts(), new FakeLocator(null)));
        Assert.Contains("ffmpeg was not found", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("winget", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Mp4_argv_snapshot()
    {
        var argv = FfmpegCommandBuilder.BuildSlideshowCommand(
            TwoScenes(), "merged.wav", "list.txt", Opts(), new FakeLocator("ffmpeg"));

        Assert.Equal("ffmpeg", argv[0]);
        Assert.Equal(new[] { "-y", "-f", "concat", "-safe", "0", "-i", "list.txt", "-i", "merged.wav" },
            argv.Skip(1).Take(9).ToArray());

        var vfIndex = Array.FindIndex(argv, 1, (a) => a == "-vf");
        Assert.True(vfIndex > 0, "must have a -vf argument");
        var filter = argv[vfIndex + 1];
        Assert.StartsWith("scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:-1:-1:color=black,format=yuv420p", filter);
        // One drawtext per scene, gated by time window.
        Assert.Equal(2, filter.Split("drawtext=").Length - 1);
        Assert.Contains("enable='between(t,0.000,2.000)'", filter);
        Assert.Contains("enable='between(t,2.000,5.000)'", filter);

        // Encoding tail: everything from -r (output frame rate) onward.
        var rIndex = Array.FindIndex(argv, 1, (a) => a == "-r");
        Assert.Equal(new[]
        {
            "-r", "30",
            "-c:v", "libx264",
            "-preset", "medium",
            "-crf", "23",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac",
            "-b:a", "192k",
            "-shortest",
            "-movflags",
            "+faststart",
            "out.mp4",
        }, argv[rIndex..]);
    }

    [Fact]
    public void Mp4_without_font_has_no_drawtext()
    {
        var opts = new VideoExportOptions("out.mp4"); // no BubbleFontPath
        var argv = FfmpegCommandBuilder.BuildSlideshowCommand(
            TwoScenes(), "merged.wav", "list.txt", opts, new FakeLocator("ffmpeg"));
        var filter = argv[Array.FindIndex(argv, 1, (a) => a == "-vf") + 1];
        Assert.DoesNotContain("drawtext", filter);
    }

    [Fact]
    public void Gif_argv_snapshot_has_palette_recipe_and_no_audio()
    {
        var opts = new VideoExportOptions("preview.gif") { Format = VideoExportFormat.PreviewGif };
        var argv = FfmpegCommandBuilder.BuildSlideshowCommand(
            TwoScenes(), "merged.wav", "list.txt", opts, new FakeLocator("ffmpeg"));

        Assert.Equal("ffmpeg", argv[0]); // FakeLocator returns "ffmpeg"
        Assert.Contains("-f", argv);
        Assert.Contains("concat", argv);
        Assert.Contains("-an", argv);
        var filter = argv[Array.FindIndex(argv, 1, (a) => a == "-vf") + 1];
        Assert.Contains("fps=8", filter);
        Assert.Contains("split[a][b];[a]palettegen[p];[b][p]paletteuse", filter);
        Assert.Equal("preview.gif", argv[^1]);
        // GIF must not carry the wav input.
        Assert.DoesNotContain("merged.wav", argv);
    }

    [Fact]
    public void Paths_with_spaces_are_separate_argv_elements()
    {
        var argv = FfmpegCommandBuilder.BuildSlideshowCommand(
            TwoScenes(), @"C:\my audios\merged.wav", @"C:\my audios\list.txt", Opts(), new FakeLocator("ffmpeg"));
        Assert.Contains(@"C:\my audios\merged.wav", argv);
        Assert.DoesNotContain(argv, a => a.Contains(' ') && a.Contains('-'));
    }

    [Fact]
    public void Invalid_options_rejected()
    {
        Assert.Throws<ArgumentException>(() =>
            FfmpegCommandBuilder.BuildSlideshowCommand(
                Array.Empty<SceneSegment>(), "m.wav", "l.txt", Opts(), new FakeLocator("ffmpeg")));
        Assert.Throws<ArgumentException>(() =>
            FfmpegCommandBuilder.BuildSlideshowCommand(
                TwoScenes(), "", "l.txt", Opts(), new FakeLocator("ffmpeg")));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FfmpegCommandBuilder.BuildSlideshowCommand(
                TwoScenes(), "m.wav", "l.txt",
                new VideoExportOptions("o.mp4") { Fps = 0 }, new FakeLocator("ffmpeg")));
    }
}