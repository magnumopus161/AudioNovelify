using AudioNovelify.ChapterLib;
using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.ChapterLib.Tests;

public class M4bBuilderTests
{
    private static readonly AudiobookMetadata Meta = new("The Book", "Narrator", "The Book");

    private static ChapterMarker[] Chapters() =>
    [
        new ChapterMarker("Prologue", 0),
        new ChapterMarker("The Road", 60_000),
    ];

    [Fact]
    public void BuildEncodeArgs_pins_aac_64k_44100_and_maps_sidecar()
    {
        var args = M4bBuilder.BuildEncodeArgs("ffmpeg", "master.wav", "meta.ffmeta");

        Assert.Equal("ffmpeg", args[0]);
        Assert.Contains("-hide_banner", args);
        Assert.Contains("-nostdin", args);
        Assert.Contains("-y", args);

        // Two inputs: wav then sidecar.
        var wavInput = IndexOfPair(args, "-i", "master.wav");
        var sidecarInput = IndexOfPair(args, "-i", "meta.ffmeta");
        Assert.True(wavInput >= 0);
        Assert.True(sidecarInput > wavInput);

        Assert.Contains("-map_metadata", args);
        Assert.Equal("1", args[IndexOf(args, "-map_metadata") + 1]);
        Assert.Contains("-map_chapters", args);
        Assert.Equal("1", args[IndexOf(args, "-map_chapters") + 1]);
        Assert.Contains("0:a", args);

        // Pinned delivery: AAC 64k 44.1 kHz stereo.
        Assert.Equal("aac", args[IndexOf(args, "-c:a") + 1]);
        Assert.Contains("64k", args);
        Assert.Equal("44100", args[IndexOf(args, "-ar") + 1]);
        Assert.Equal("2", args[IndexOf(args, "-ac") + 1]);

        // No loudnorm without a measurement.
        Assert.DoesNotContain("-af", args);
    }

    [Fact]
    public void BuildEncodeArgs_adds_linear_loudnorm_to_audiobook_profile()
    {
        var measured = new LoudnessMeasurement(-23.5, -6.2, 8.1);
        var args = M4bBuilder.BuildEncodeArgs("ffmpeg", "master.wav", "meta.ffmeta", measured);

        var filterIndex = IndexOf(args, "-af");
        Assert.True(filterIndex >= 0);
        var filter = args[filterIndex + 1];
        Assert.StartsWith("loudnorm=I=-18:TP=-2:LRA=10", filter, StringComparison.Ordinal);
        Assert.Contains("measured_I=-23.5", filter, StringComparison.Ordinal);
        Assert.Contains("measured_TP=-6.2", filter, StringComparison.Ordinal);
        Assert.Contains("measured_LRA=8.1", filter, StringComparison.Ordinal);
        Assert.Contains("linear=true", filter, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildEncodeArgs_attaches_chapter_images_with_disposition()
    {
        var images = new[]
        {
            new ChapterImage(0, "/img/ch1.png"),
            new ChapterImage(1, "/img/ch2.jpg"),
        };
        var args = M4bBuilder.BuildEncodeArgs("ffmpeg", "master.wav", "meta.ffmeta", null, null, images);

        Assert.Contains("-i", args);
        Assert.Contains("/img/ch1.png", args);
        Assert.Contains("/img/ch2.jpg", args);

        // Images map as video streams 2 and 3 with attached_pic disposition.
        Assert.Contains("2:v", args);
        Assert.Contains("3:v", args);
        Assert.Contains("attached_pic", args);
        var disp2 = IndexOf(args, "-disposition:2");
        Assert.True(disp2 >= 0);
        Assert.Equal("attached_pic", args[disp2 + 1]);
        var disp3 = IndexOf(args, "-disposition:3");
        Assert.True(disp3 >= 0);
        Assert.Equal("attached_pic", args[disp3 + 1]);
    }

    [Fact]
    public async Task BuildAsync_writes_sidecar_deletes_it_and_returns_success()
    {
        var dir = TempDir();
        try
        {
            var outPath = Path.Combine(dir, "book.m4b");
            var runner = new FakeFfmpegRunner().OnResult(new FfmpegResult(0, "", ""));

            var result = await new M4bBuilder(runner).BuildAsync(
                "ffmpeg", Path.Combine(dir, "master.wav"), outPath, Meta, Chapters(), 300_000);

            Assert.True(result.Succeeded);
            Assert.False(result.Skipped);
            Assert.Equal(Path.GetFullPath(outPath), result.OutputPath);

            var call = Assert.Single(runner.Calls);
            var sidecar = call.Single(a => a.EndsWith(".tmp", StringComparison.Ordinal));
            Assert.True(File.Exists(sidecar) is false, "sidecar must be deleted after the run");
            // The sidecar path was passed as the second input.
            Assert.Contains(sidecar, call);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task BuildAsync_skips_gracefully_when_ffmpeg_cannot_start()
    {
        var dir = TempDir();
        try
        {
            var runner = new FakeFfmpegRunner().OnDefault(
                new FfmpegResult(-1, "", "ffmpeg could not be started: file not found"));

            var result = await new M4bBuilder(runner).BuildAsync(
                "ffmpeg-missing.exe", Path.Combine(dir, "master.wav"),
                Path.Combine(dir, "book.m4b"), Meta, Chapters(), 300_000);

            Assert.True(result.Skipped);
            Assert.False(result.Succeeded);
            Assert.Contains("could not be started", result.Reason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task BuildAsync_skips_when_runner_throws_file_not_found()
    {
        var dir = TempDir();
        try
        {
            var result = await new M4bBuilder(new ThrowingRunner(new FileNotFoundException("nope")))
                .BuildAsync("ffmpeg", Path.Combine(dir, "master.wav"),
                    Path.Combine(dir, "book.m4b"), Meta, Chapters(), 300_000);

            Assert.True(result.Skipped);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task BuildAsync_fails_on_nonzero_exit_with_stderr_tail()
    {
        var dir = TempDir();
        try
        {
            var runner = new FakeFfmpegRunner().OnResult(
                new FfmpegResult(1, "", "Error opening output file"));

            var result = await new M4bBuilder(runner).BuildAsync(
                "ffmpeg", Path.Combine(dir, "master.wav"),
                Path.Combine(dir, "book.m4b"), Meta, Chapters(), 300_000);

            Assert.False(result.Succeeded);
            Assert.False(result.Skipped);
            Assert.Contains("code 1", result.Reason, StringComparison.Ordinal);
            Assert.Contains("Error opening output file", result.Reason, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task BuildAsync_fails_on_empty_chapters()
    {
        var dir = TempDir();
        try
        {
            var runner = new FakeFfmpegRunner();
            var result = await new M4bBuilder(runner).BuildAsync(
                "ffmpeg", Path.Combine(dir, "master.wav"),
                Path.Combine(dir, "book.m4b"), Meta, [], 300_000);

            Assert.False(result.Succeeded);
            Assert.Empty(runner.Calls); // never invoked ffmpeg
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task BuildAsync_skips_missing_image_files_but_keeps_present_ones()
    {
        var dir = TempDir();
        try
        {
            var imgDir = Path.Combine(dir, "img");
            Directory.CreateDirectory(imgDir);
            var present = Path.Combine(imgDir, "ch1.png");
            await File.WriteAllTextAsync(present, "not really a png");

            var runner = new FakeFfmpegRunner().OnResult(new FfmpegResult(0, "", ""));
            var result = await new M4bBuilder(runner).BuildAsync(
                "ffmpeg", Path.Combine(dir, "master.wav"), Path.Combine(dir, "book.m4b"),
                Meta, Chapters(), 300_000, null,
                [new ChapterImage(0, present), new ChapterImage(1, Path.Combine(imgDir, "gone.jpg"))]);

            Assert.True(result.Succeeded);
            var call = Assert.Single(runner.Calls);
            Assert.Contains(present, call);
            Assert.DoesNotContain(Path.Combine(imgDir, "gone.jpg"), call);
            Assert.DoesNotContain("disposition:3", call); // only one usable image -> input 2 only
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static int IndexOf(IReadOnlyList<string> args, string value)
    {
        for (var i = 0; i < args.Count; i++)
            if (args[i] == value)
                return i;
        return -1;
    }

    private static int IndexOfPair(IReadOnlyList<string> args, string flag, string value)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == flag && args[i + 1] == value)
                return i;
        return -1;
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "chapterlib-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class ThrowingRunner(Exception ex) : IFfmpegRunner
    {
        public Task<FfmpegResult> RunAsync(IReadOnlyList<string> argv, CancellationToken ct = default)
            => Task.FromException<FfmpegResult>(ex);
    }
}

public class ChapterImageStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "chapterlib-img-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Resolves_explicit_path_when_file_exists()
    {
        Directory.CreateDirectory(_dir);
        var img = Path.Combine(_dir, "scene.png");
        File.WriteAllText(img, "x");

        var store = new ChapterImageStore();
        var resolved = store.ResolveImages(
        [
            new ChapterMarker("C1", 0) { },
        ]);
        // No folder and no explicit path -> null.
        Assert.Null(Assert.Single(resolved));

        var withPath = new ChapterMarker("C1", 0, chapterImagePath: img);
        var resolved2 = new ChapterImageStore().ResolveImages([withPath]);
        Assert.Equal(img, Assert.Single(resolved2));
    }

    [Fact]
    public void Missing_explicit_file_resolves_null()
    {
        var store = new ChapterImageStore();
        var marker = new ChapterMarker("C1", 0, chapterImagePath: Path.Combine(_dir, "gone.png"));
        Assert.Null(Assert.Single(store.ResolveImages([marker])));
    }

    [Fact]
    public void Folder_lookup_uses_one_based_chapter_number_and_extension_preference()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "chapter2.jpg"), "x");
        // chapter1.webp exists too; png is preferred, so chapter1.png would win if present.
        File.WriteAllText(Path.Combine(_dir, "chapter1.webp"), "x");

        var store = new ChapterImageStore(_dir);
        var markers = new List<ChapterMarker>
        {
            new ChapterMarker("C1", 0) { Index = 0 },
            new ChapterMarker("C2", 1000) { Index = 1 },
            new ChapterMarker("C3", 2000) { Index = 2 }, // no file
        };

        var resolved = store.ResolveImages(markers);

        Assert.Equal(Path.Combine(_dir, "chapter1.webp"), resolved[0]);
        Assert.Equal(Path.Combine(_dir, "chapter2.jpg"), resolved[1]);
        Assert.Null(resolved[2]);
    }

    [Fact]
    public void Null_folder_only_uses_explicit_paths()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "chapter1.png"), "x");

        var resolved = new ChapterImageStore(imageFolder: null)
            .ResolveImages([new ChapterMarker("C1", 0) { Index = 0 }]);

        Assert.Null(Assert.Single(resolved));
    }
}

public class LocalFfmpegRunnerTests
{
    [Fact]
    public async Task Missing_executable_returns_failed_result_not_exception()
    {
        var runner = new LocalFfmpegRunner(TimeSpan.FromSeconds(10));
        var result = await runner.RunAsync(
            [Path.Combine(Path.GetTempPath(), "definitely-not-ffmpeg-" + Guid.NewGuid().ToString("N") + ".exe"), "-h"]);

        Assert.Equal(-1, result.ExitCode);
        Assert.StartsWith("ffmpeg could not be started", result.StdErrTail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Timeout_kills_the_process()
    {
        var runner = new LocalFfmpegRunner(TimeSpan.FromMilliseconds(200));
        // ping -n is slow enough on Windows to outlast the timeout.
        await Assert.ThrowsAsync<TimeoutException>(() =>
            runner.RunAsync(["ping", "-n", "6", "127.0.0.1"]));
    }

    [Fact]
    public async Task Rejects_empty_argv_and_nonpositive_timeout()
    {
        var runner = new LocalFfmpegRunner();
        await Assert.ThrowsAsync<ArgumentException>(() => runner.RunAsync([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LocalFfmpegRunner(TimeSpan.Zero));
    }
}