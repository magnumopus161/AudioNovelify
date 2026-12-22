using System.Text.Json;
using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.ExportKit.Tests;

public class OutputLayoutTests : IDisposable
{
    private readonly string _root;

    public OutputLayoutTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "exportkit-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static ExportProfile FullProfile() => new()
    {
        Name = "full",
        Targets =
        [
            ExportTarget.AudioOnly,
            ExportTarget.AudioWithBgm,
            ExportTarget.Video,
            ExportTarget.Subtitles,
            ExportTarget.M4b,
            ExportTarget.Podcast,
        ],
        Quality = ExportQuality.Podcast,
    };

    private static readonly DateTimeOffset Stamp = new(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OutputsRootFor_IsOutputsUnderProjectDir()
    {
        var root = OutputLayout.OutputsRootFor(_root);
        Assert.Equal(Path.Combine(_root, "outputs"), root);
    }

    [Fact]
    public void ResolveAndCreate_PlacesEveryKindInItsFolder()
    {
        var resolution = new OutputLayout().ResolveAndCreate(_root, FullProfile(), "Novel", Stamp);
        var outputsRoot = resolution.OutputsRoot;

        foreach (var output in resolution.Manifest.Outputs)
        {
            Assert.True(Directory.Exists(output.Directory), $"Missing dir {output.Directory}");
            Assert.StartsWith(outputsRoot, output.Path, StringComparison.Ordinal);
        }

        Assert.Equal(Path.Combine(outputsRoot, "audio", "Novel-20261222-audio.wav"),
            resolution.For(ExportTarget.AudioOnly)!.Path);
        Assert.Equal(Path.Combine(outputsRoot, "audio", "Novel-20261222-audio-bgm.wav"),
            resolution.For(ExportTarget.AudioWithBgm)!.Path);
        Assert.Equal(Path.Combine(outputsRoot, "video", "Novel-20261222-video.mp4"),
            resolution.For(ExportTarget.Video)!.Path);
        Assert.Equal(Path.Combine(outputsRoot, "subtitles", "Novel-20261222-subtitles.srt"),
            resolution.For(ExportTarget.Subtitles)!.Path);
        Assert.Equal(Path.Combine(outputsRoot, "publish", "Novel-20261222-m4b"),
            resolution.For(ExportTarget.M4b)!.Path);
        Assert.True(resolution.For(ExportTarget.M4b)!.IsDirectory);
        Assert.True(resolution.For(ExportTarget.Podcast)!.IsDirectory);
    }

    [Fact]
    public void ResolveAndCreate_ResolutionDoesNotOverwriteExistingFile()
    {
        var layout = new OutputLayout();

        var first = layout.ResolveAndCreate(_root, FullProfile(), "Novel", Stamp);
        var videoPath = first.For(ExportTarget.Video)!.Path;
        File.WriteAllText(videoPath, "existing render");

        // Resolve again at the same stamp: the video slot must move, not clobber.
        var second = layout.ResolveAndCreate(_root, FullProfile(), "Novel", Stamp);
        var secondVideo = second.For(ExportTarget.Video)!.Path;

        Assert.NotEqual(videoPath, secondVideo);
        // Collision suffix goes BEFORE the extension: x-1.mp4, not x.mp4-1.
        Assert.Equal(
            Path.ChangeExtension(videoPath, null) + "-1.mp4",
            secondVideo);
        Assert.Equal("existing render", File.ReadAllText(videoPath));

        // A third resolution stacks another suffix.
        File.WriteAllText(secondVideo, "second render");
        var third = layout.ResolveAndCreate(_root, FullProfile(), "Novel", Stamp);
        var thirdVideo = third.For(ExportTarget.Video)!.Path;
        Assert.Equal(
            Path.ChangeExtension(videoPath, null) + "-2.mp4",
            thirdVideo);
        Assert.Equal("existing render", File.ReadAllText(videoPath));
        Assert.Equal("second render", File.ReadAllText(secondVideo));
    }

    [Fact]
    public void AvoidCollision_FirstCandidateWhenFree_SuffixesOnExisting()
    {
        var dir = Path.Combine(_root, "collide");
        Directory.CreateDirectory(dir);
        var base0 = Path.Combine(dir, "x.wav");

        Assert.Equal(base0, OutputLayout.AvoidCollision(base0, isDirectory: false));

        File.WriteAllText(base0, "hi");
        Assert.Equal(Path.Combine(dir, "x-1.wav"), OutputLayout.AvoidCollision(base0, isDirectory: false));

        File.WriteAllText(Path.Combine(dir, "x-1.wav"), "hi");
        Assert.Equal(Path.Combine(dir, "x-2.wav"), OutputLayout.AvoidCollision(base0, isDirectory: false));
    }

    [Fact]
    public void ResolveAndCreate_WritesManifestJsonBesideOutputs()
    {
        new OutputLayout().ResolveAndCreate(_root, FullProfile(), "Novel", Stamp);

        var manifestPath = Path.Combine(_root, "outputs", OutputManifest.FileName);
        Assert.True(File.Exists(manifestPath));

        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        Assert.Equal("full", doc.RootElement.GetProperty("profileName").GetString());
        Assert.Equal(128, doc.RootElement.GetProperty("bitrateKbps").GetInt32());
        Assert.Equal(44100, doc.RootElement.GetProperty("sampleRateHz").GetInt32());
        Assert.Equal(-16.0, doc.RootElement.GetProperty("targetLufs").GetDouble());
        Assert.Equal(6, doc.RootElement.GetProperty("outputs").GetArrayLength());
    }

    [Fact]
    public void Manifest_RoundTripsThroughReadManifest()
    {
        var layout = new OutputLayout();
        var resolution = layout.ResolveAndCreate(_root, FullProfile(), "Novel", Stamp);
        var manifestPath = Path.Combine(resolution.OutputsRoot, OutputManifest.FileName);

        var read = OutputLayout.ReadManifest(manifestPath);
        Assert.Equal(resolution.Manifest.ProfileName, read.ProfileName);
        Assert.Equal(resolution.Manifest.ResolvedUtc, read.ResolvedUtc);
        Assert.Equal(resolution.Manifest.Outputs.Count, read.Outputs.Count);
        Assert.Equal(
            resolution.For(ExportTarget.Video)!.Path,
            read.Outputs.First(o => o.Target == ExportTarget.Video).Path);
    }

    [Fact]
    public void ResolveAndCreate_WithoutManifestFlag_WritesNoJson()
    {
        var resolution = new OutputLayout().ResolveAndCreate(
            _root, FullProfile(), "Novel", Stamp, writeManifest: false);
        Assert.False(File.Exists(Path.Combine(resolution.OutputsRoot, OutputManifest.FileName)));
    }

    [Fact]
    public void ResolveAndCreate_RejectsBlankInputs()
    {
        Assert.Throws<ArgumentException>(() => new OutputLayout().ResolveAndCreate(" ", FullProfile(), "N"));
        Assert.Throws<ArgumentException>(() => new OutputLayout().ResolveAndCreate(_root, FullProfile(), " "));
        Assert.Throws<ArgumentNullException>(() => new OutputLayout().ResolveAndCreate(_root, null!, "N"));
    }

    [Fact]
    public void For_ReturnsNullForSkippedTargets()
    {
        var profile = new ExportProfile { Name = "video-only", Targets = [ExportTarget.Video] };
        var resolution = new OutputLayout().ResolveAndCreate(_root, profile, "N", Stamp);
        Assert.Null(resolution.For(ExportTarget.Podcast));
        Assert.Single(resolution.Manifest.Outputs);
    }
}