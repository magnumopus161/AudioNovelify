using System.Text.Json;
using AudioNovelify.Distribution;
using Xunit;

namespace AudioNovelify.Distribution.Tests;

/// <summary>
/// Invocation coverage for the Result page's Publish-pack wiring: the podcast
/// profile driven through the orchestrator exactly the way the Uno component
/// does it (sidecar ensured, scene image resolved, pack folder under exports),
/// verified with fake steps / the recording runner. The component itself is a
/// net10.0-desktop Uno type and cannot be referenced here; this test pins the
/// contract the component relies on.
/// </summary>
public class PublishPackInvocationTests : IDisposable
{
    private readonly string _tempRoot =
        Path.Combine(Path.GetTempPath(), "an-dist-publish-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort */ }
    }

    private const string MeasureStderr = """
        {
                "input_i" : "-23.10",
                "input_tp" : "-5.90",
                "input_lra" : "8.40",
                "input_thresh" : "-33.10"
        }
        """;

    /// <summary>
    /// Mirrors ResultComponent.EnsureEpisodeMetadata: creates the sidecar when
    /// missing, preserves an existing one.
    /// </summary>
    private static string EnsureEpisodeMetadata(string sourceWavPath, string seriesName)
    {
        var metaPath = sourceWavPath + ".meta.json";
        if (File.Exists(metaPath))
            return metaPath;

        var meta = new EpisodeMetadataFile
        {
            Series = string.IsNullOrWhiteSpace(seriesName) ? "AudioNovelify" : seriesName.Trim(),
            EpisodeNumber = 1,
            Title = seriesName,
            Description = "",
            PublishedUtc = DateTimeOffset.UtcNow,
        };
        File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
        return metaPath;
    }

    [Fact]
    public async Task PublishPack_FullInvocation_ProducesManifestWithThreeSteps()
    {
        // Arrange: the component's exact call shape — mixed wav as source,
        // exports\podcast as the pack folder, project name as series.
        var exportsDir = Path.Combine(_tempRoot, "exports");
        Directory.CreateDirectory(exportsDir);
        var sourceWav = Path.Combine(exportsDir, "MyBook_mixed.wav");
        File.WriteAllText(sourceWav, "RIFFfake");
        var packDir = Path.Combine(exportsDir, "podcast");

        var metaPath = EnsureEpisodeMetadata(sourceWav, "My Book");
        Assert.True(File.Exists(metaPath));

        var runner = new RecordingFfmpegRunner()
            .OnResult(0, stderr: MeasureStderr) // loudnorm measure
            .OnResult(0)                        // loudnorm apply (mp3)
            .OnResult(0);                       // cover art (solid-color fallback: no scene image)
        // The apply pass must materialize the mp3 (like real ffmpeg); mirror the
        // WrappingRunner pattern from PodcastProfileExecutionTests.
        var applyRunner = new MaterializingRunner(runner, Path.Combine(packDir, "ep01.mp3"));
        var profile = new PodcastProfile(applyRunner, "https://example.com/placeholder-feed",
            channelDescription: "My Book — an AudioNovelify production");

        // Act: the same orchestrator call the Result page makes.
        var result = await new PublishPackOrchestrator()
            .RunAsync(profile, new ExportContext(sourceWav, packDir));

        // Assert: success manifest with the three profile steps, on disk.
        Assert.True(result.Succeeded,
            string.Join("; ", result.Manifest.Steps.Where(s => !s.Ok).Select(s => s.Error)));
        Assert.Equal("podcast-mp3", result.Manifest.ProfileId);
        Assert.Equal(["master-audio", "cover-art", "deliverables"],
            result.Manifest.Steps.Select(s => s.StepId));

        var manifestPath = Path.Combine(packDir, "manifest.json");
        Assert.True(File.Exists(manifestPath));
        var read = PublishPackOrchestrator.ReadManifest(manifestPath);
        Assert.True(read.Succeeded);
        Assert.Equal(3, read.Steps.Count);
    }

    /// <summary>Second ffmpeg call materializes the mp3, mimicking the real apply pass.</summary>
    private sealed class MaterializingRunner(RecordingFfmpegRunner inner, string mp3Path) : IFfmpegProcessRunner
    {
        private int _call;

        public async Task<FfmpegRunResult> RunAsync(IReadOnlyList<string> argv, CancellationToken ct = default)
        {
            _call++;
            if (_call == 2)
                await File.WriteAllTextAsync(mp3Path, "ID3fake-audio-bytes", ct);
            return await inner.RunAsync(argv, ct);
        }
    }

    [Fact]
    public void EnsureEpisodeMetadata_PreservesExistingSidecar()
    {
        Directory.CreateDirectory(_tempRoot);
        var source = Path.Combine(_tempRoot, "merged.wav");
        File.WriteAllText(source, "RIFFfake");
        var metaPath = source + ".meta.json";
        var custom = new EpisodeMetadataFile
        {
            Series = "User's Own Series",
            EpisodeNumber = 7,
            Title = "Hand-Tuned",
            Description = "Edited by hand.",
        };
        File.WriteAllText(metaPath, JsonSerializer.Serialize(custom));

        // The component's ensure step must not clobber a user-edited sidecar.
        EnsureEpisodeMetadata(source, "Project Default");

        var read = JsonSerializer.Deserialize<EpisodeMetadataFile>(File.ReadAllText(metaPath));
        Assert.Equal("User's Own Series", read!.Series);
        Assert.Equal(7, read.EpisodeNumber);
    }

    [Fact]
    public async Task PublishPack_MissingSidecarAfterEnsure_StillFailsAtMasterStep()
    {
        // Defense in depth: if the ensure step is ever skipped (or the file is
        // deleted between ensure and run), the orchestrator must fail the
        // master step, not crash.
        Directory.CreateDirectory(_tempRoot);
        var source = Path.Combine(_tempRoot, "merged.wav");
        File.WriteAllText(source, "RIFFfake"); // no sidecar

        var profile = new PodcastProfile(new RecordingFfmpegRunner(), "https://example.com/feed");
        var result = await new PublishPackOrchestrator()
            .RunAsync(profile, new ExportContext(source, Path.Combine(_tempRoot, "pack")));

        Assert.False(result.Succeeded);
        Assert.Contains("sidecar", result.Manifest.Steps[0].Error, StringComparison.OrdinalIgnoreCase);
    }
}