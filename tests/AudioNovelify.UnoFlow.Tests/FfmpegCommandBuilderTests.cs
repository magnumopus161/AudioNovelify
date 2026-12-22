using System.Diagnostics;
using AudioNovelify.VisualExport;
using Xunit;

namespace AudioNovelify.UnoFlow.Tests;

/// <summary>
/// Video export command plan: FfmpegCommandBuilder argv correctness from fake scene
/// images + audio (no ffmpeg needed), plus one Live slideshow when ffmpeg is on PATH.
/// </summary>
public class FfmpegCommandBuilderTests
{
    private static readonly string FakeFfmpeg = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    private sealed class FakeLocator(string? path) : IFfmpegLocator
    {
        public string? FindFfmpeg() => path;
    }

    private static IReadOnlyList<SceneSegment> TwoScenes() => new[]
    {
        new SceneSegment(@"C:\scenes\one.png", 0, 1000, "Aria", "first scene"),
        new SceneSegment(@"C:\scenes\two.png", 1500, 2000, "Aria", "second scene"),
    };

    private static VideoExportOptions Options(string outPath = @"C:\out\episode.mp4") =>
        new(outPath, BubbleFontPath: null);

    // ---- argv correctness (pure; fake locator) -------------------------------------

    [Fact]
    public void Slideshow_Mp4_CommandShapeIsCorrect()
    {
        var argv = FfmpegCommandBuilder.BuildSlideshowCommand(
            TwoScenes(), "a.wav", "c.txt", Options(), new FakeLocator(FakeFfmpeg));

        Assert.Equal(FakeFfmpeg, argv[0]);
        Assert.Contains("-y", argv);
        Assert.Contains("-f", argv);
        // concat demuxer input followed by the audio input. Asserted by scanning
        // (sibling threads may reorder or add flags around the inputs).
        var concatFlagIdx = -1;
        for (var i = 0; i < argv.Length - 1; i++)
            if (argv[i] == "-f" && argv[i + 1] == "concat") { concatFlagIdx = i; break; }
        Assert.True(concatFlagIdx >= 0, "expected '-f concat' demuxer input");
        Assert.Equal("-safe", argv[concatFlagIdx + 2]);
        Assert.Equal("0", argv[concatFlagIdx + 3]);
        var concatListIdx = Array.IndexOf(argv, "c.txt", concatFlagIdx);
        Assert.True(concatListIdx > concatFlagIdx);
        Assert.Equal("-i", argv[concatListIdx - 1]);
        var audioIdx = Array.IndexOf(argv, "a.wav", concatListIdx);
        Assert.True(audioIdx > concatListIdx);
        Assert.Equal("-i", argv[audioIdx - 1]);

        // codecs and safety flags
        Assert.Contains("libx264", argv);
        Assert.Contains("yuv420p", argv);
        Assert.Contains("aac", argv);
        Assert.Contains("192k", argv);
        Assert.Contains("-shortest", argv);
        Assert.Contains("+faststart", argv);
        Assert.Equal(@"C:\out\episode.mp4", argv[^1]);
    }

    [Fact]
    public void Slideshow_UsesInjectedLocator_NotPathLookup()
    {
        // A locator naming a specific binary wins over PATH resolution.
        var argv = FfmpegCommandBuilder.BuildSlideshowCommand(
            TwoScenes(), "a.wav", "c.txt", Options(), new FakeLocator(@"C:\tools\ffmpeg.exe"));
        Assert.Equal(@"C:\tools\ffmpeg.exe", argv[0]);
    }

    [Fact]
    public void Slideshow_NoFfmpegFound_ThrowsFfmpegNotFound()
    {
        Assert.Throws<FfmpegNotFoundException>(() =>
            FfmpegCommandBuilder.BuildSlideshowCommand(TwoScenes(), "a.wav", "c.txt", Options(), new FakeLocator(null)));
    }

    [Fact]
    public void Slideshow_NoScenes_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            FfmpegCommandBuilder.BuildSlideshowCommand(
                Array.Empty<SceneSegment>(), "a.wav", "c.txt", Options(), new FakeLocator(FakeFfmpeg)));
    }

    [Fact]
    public void Slideshow_BadOptions_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FfmpegCommandBuilder.BuildSlideshowCommand(
                TwoScenes(), "a.wav", "c.txt",
                Options() with { Fps = 0 }, new FakeLocator(FakeFfmpeg)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FfmpegCommandBuilder.BuildSlideshowCommand(
                TwoScenes(), "a.wav", "c.txt",
                Options() with { Width = 0 }, new FakeLocator(FakeFfmpeg)));
    }

    [Fact]
    public void Slideshow_FilterChain_NormalizesCanvasAndGatesBubbles()
    {
        var argv = FfmpegCommandBuilder.BuildSlideshowCommand(
            TwoScenes(), "a.wav", "c.txt",
            Options() with { BubbleFontPath = @"C:\fonts\arial.ttf" },
            new FakeLocator(FakeFfmpeg));

        var vfIdx = Array.IndexOf(argv, "-vf");
        Assert.True(vfIdx >= 0);
        var filter = argv[vfIdx + 1];

        // Canvas normalization first, then one gated drawtext per segment with text.
        Assert.StartsWith("scale=1280:720:", filter);
        Assert.Contains("pad=1280:720:", filter);
        Assert.Contains("format=yuv420p", filter);
        Assert.Contains("drawtext", filter);
        Assert.Contains("enable='between(t,0.000,1.000)'", filter);
        Assert.Contains("enable='between(t,1.500,3.500)'", filter);
    }

    [Fact]
    public void Slideshow_PreviewGif_NoAudioPaletteOptimized()
    {
        var argv = FfmpegCommandBuilder.BuildSlideshowCommand(
            TwoScenes(), "a.wav", "c.txt",
            Options(@"C:\out\preview.gif") with { Format = VideoExportFormat.PreviewGif },
            new FakeLocator(FakeFfmpeg));

        Assert.Equal(FakeFfmpeg, argv[0]);
        Assert.Contains("-an", argv); // GIF cannot carry audio
        var vfIdx = Array.IndexOf(argv, "-vf");
        Assert.True(vfIdx >= 0);
        Assert.Contains("palettegen", argv[vfIdx + 1]);
        Assert.Contains("paletteuse", argv[vfIdx + 1]);
        Assert.Equal(@"C:\out\preview.gif", argv[^1]);
    }

    [Fact]
    public void PathsWithSpaces_AreSafeByConstruction_EachArgSeparateElement()
    {
        var argv = FfmpegCommandBuilder.BuildSlideshowCommand(
            TwoScenes(), @"C:\my audio\mixed wav.wav", @"C:\my scenes\list.txt",
            Options(@"C:\my out\ep is here.mp4"), new FakeLocator(FakeFfmpeg));

        // The spacey paths appear as whole argv elements, never shell-quoted inside one.
        Assert.Contains(@"C:\my audio\mixed wav.wav", argv);
        Assert.Contains(@"C:\my scenes\list.txt", argv);
        Assert.Equal(@"C:\my out\ep is here.mp4", argv[^1]);
        Assert.DoesNotContain(argv, a => a.Contains('"'));
    }

    // ---- Scene planning feeding the command plan -----------------------------------

    [Fact]
    public void ScenePlan_ConcatFile_RepeatsFirstEntryAndQuotesPaths()
    {
        var segments = SceneTimelineBuilder.Build(new[]
        {
            new SceneInput("first", @"C:\scenes\one.png", 0, 1000, "Aria"),
            new SceneInput("second", @"C:\scenes\two.png", 1000, 500, "Aria"),
        });
        var content = SceneTimelineBuilder.BuildConcatFileContent(segments);

        // Concat demuxer contract: first path repeated as final bare entry.
        // Paths are emitted as absolute, forward-slashed, single-quoted.
        var lines = content.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        Assert.Equal(lines[0], lines[^1]);
        Assert.Contains("duration 1.000", content);
        Assert.Contains("duration 0.500", content);
        Assert.All(lines.Where(l => l.StartsWith("file '")),
            l =>
            {
                Assert.EndsWith("'", l);
                Assert.StartsWith($"file '{Path.GetFullPath(@"C:\scenes").Replace('\\', '/')}", l);
            });
    }

    [Fact]
    public void ScenePlan_MergesConsecutiveSameImage_KeepsOthers()
    {
        var segments = SceneTimelineBuilder.Build(new[]
        {
            new SceneInput("a", @"C:\s\a.png", 0, 1000, "X"),
            new SceneInput("b", @"C:\s\a.png", 1000, 1000, "X"), // same image, contiguous
            new SceneInput("c", @"C:\s\b.png", 2000, 1000, "Y"),
        });

        Assert.Equal(2, segments.Count);
        Assert.Equal(2000, segments[0].DurationMs);
        Assert.Contains("a\nb", segments[0].Text); // texts merged with newline
    }

    // ---- Live smoke test: one tiny 2-second slideshow (only when ffmpeg present) ----

    [Trait("Category", "Live")]
    [Fact]
    public async Task Live_TwoSecondSlideshow_ProducesPlayableMp4()
    {
        var ffmpeg = new PathFfmpegLocator().FindFfmpeg();
        if (ffmpeg is null) return; // xunit v2 has no skip: no ffmpeg on PATH => pass quietly (documented in README)

        var dir = Path.Combine(Path.GetTempPath(), $"an_live_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // One generated PNG scene image (ffmpeg lavfi, no external assets).
            var imgPath = Path.Combine(dir, "scene.png");
            using (var gen = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                ArgumentList = { "-y", "-f", "lavfi", "-i", "color=c=navy:s=320x240:d=0.1", "-frames:v", "1", imgPath },
            })!)
            {
                gen.StandardInput.Close();
                await gen.WaitForExitAsync().ConfigureAwait(false);
                Assert.True(gen.ExitCode == 0 && File.Exists(imgPath), "failed to generate scene image");
            }

            // Two-scene slideshow, ~2 seconds total, silent audio track from anullsrc.
            var segments = SceneTimelineBuilder.Build(new[]
            {
                new SceneInput("first", imgPath, 0, 1000, "Aria"),
                new SceneInput("second", imgPath, 1000, 1000, "Aria"),
            });
            var mp4Path = Path.Combine(dir, "out.mp4");
            var concatPath = Path.Combine(dir, "out.concat.txt");
            await File.WriteAllTextAsync(concatPath, SceneTimelineBuilder.BuildConcatFileContent(segments));

            var audioPath = Path.Combine(dir, "silent.wav");
            using (var gen = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                ArgumentList = { "-y", "-f", "lavfi", "-i", "anullsrc=r=24000:cl=mono", "-t", "2", audioPath },
            })!)
            {
                gen.StandardInput.Close();
                await gen.WaitForExitAsync().ConfigureAwait(false);
                Assert.True(gen.ExitCode == 0 && File.Exists(audioPath), "failed to generate silent audio");
            }

            var argv = FfmpegCommandBuilder.BuildSlideshowCommand(
                segments, audioPath, concatPath,
                new VideoExportOptions(mp4Path, Width: 320, Height: 240),
                new FakeLocator(ffmpeg));

            var runner = new FfmpegRunner();
            var result = await runner.RunAsync(argv, timeout: TimeSpan.FromMinutes(2));

            Assert.Equal(0, result.ExitCode);
            Assert.True(File.Exists(mp4Path), "mp4 was not produced");
            Assert.True(new FileInfo(mp4Path).Length > 1000, "mp4 suspiciously small");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}