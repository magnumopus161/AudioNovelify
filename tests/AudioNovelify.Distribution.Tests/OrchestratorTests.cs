using System.Text.Json;
using AudioNovelify.Distribution;
using Xunit;

namespace AudioNovelify.Distribution.Tests;

public class OrchestratorTests : IDisposable
{
    private readonly string _tempRoot =
        Path.Combine(Path.GetTempPath(), "an-dist-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort */ }
    }

    private sealed class FakeProfile(string id, params (string Name, Func<ExportContext, Task<ManifestStepResult>> Run)[] steps)
        : IExportProfile
    {
        public List<string> Executed { get; } = [];
        public string Id => id;
        public string DisplayName => "Fake " + id;

        public IReadOnlyList<ExportStep> BuildPlan(ExportContext context) => steps
            .Select(s => new ExportStep(s.Name, s.Name, async (ctx, ct) =>
            {
                Executed.Add(s.Name);
                return await s.Run(ctx);
            }))
            .ToList();
    }

    private static Task<ManifestStepResult> Ok(string name) =>
        Task.FromResult(new ManifestStepResult(name, true, [new ManifestArtifact("test", name)]));

    private static Task<ManifestStepResult> Fail(string name, string error = "boom") =>
        Task.FromResult(new ManifestStepResult(name, false, Error: error));

    [Fact]
    public async Task RunAsync_ExecutesStepsInOrder()
    {
        var profile = new FakeProfile("fake",
            ("one", _ => Ok("one")),
            ("two", _ => Ok("two")),
            ("three", _ => Ok("three")));

        var result = await new PublishPackOrchestrator().RunAsync(profile, new ExportContext("src.wav", _tempRoot));

        Assert.True(result.Succeeded);
        Assert.Equal(["one", "two", "three"], profile.Executed);
        Assert.Equal(["one", "two", "three"], result.Manifest.Steps.Select(s => s.StepId));
    }

    [Fact]
    public async Task RunAsync_StopsAtFirstFailureAndReportsIt()
    {
        var profile = new FakeProfile("fake",
            ("one", _ => Ok("one")),
            ("two", _ => Fail("two", "step two exploded")),
            ("three", _ => Ok("three")));

        var result = await new PublishPackOrchestrator().RunAsync(profile, new ExportContext("src.wav", _tempRoot));

        Assert.False(result.Succeeded);
        Assert.Equal(["one", "two"], profile.Executed); // three never ran
        Assert.False(result.Manifest.Steps[^1].Ok);
        Assert.Equal("step two exploded", result.Manifest.Steps[^1].Error);
    }

    [Fact]
    public async Task RunAsync_CapturesThrownExceptionAsStepFailure()
    {
        var profile = new FakeProfile("fake",
            ("one", _ => throw new InvalidOperationException("disk on fire")),
            ("two", _ => Ok("two")));

        var result = await new PublishPackOrchestrator().RunAsync(profile, new ExportContext("src.wav", _tempRoot));

        Assert.False(result.Succeeded);
        Assert.Equal("disk on fire", result.Manifest.Steps[0].Error);
    }

    [Fact]
    public async Task RunAsync_WritesManifestJsonWithProfileIdAndArtifacts()
    {
        var outDir = Path.Combine(_tempRoot, "pack");
        var profile = new FakeProfile("podcast-mp3",
            ("one", _ => Ok("one")),
            ("two", _ => Ok("two")));

        var result = await new PublishPackOrchestrator().RunAsync(profile, new ExportContext("src.wav", outDir));
        Assert.True(result.Succeeded);

        var manifestPath = Path.Combine(outDir, "manifest.json");
        Assert.True(File.Exists(manifestPath));

        // Round-trip through the reader.
        var read = PublishPackOrchestrator.ReadManifest(manifestPath);
        Assert.Equal("podcast-mp3", read.ProfileId);
        Assert.True(read.Succeeded);
        Assert.Equal(2, read.Steps.Count);
        Assert.Equal("one", read.Steps[0].Artifacts![0].Path);

        // And the raw JSON is human-readable (indented, web casing).
        var raw = File.ReadAllText(manifestPath);
        Assert.Contains("\"profileId\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"succeeded\": true", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        var profile = new FakeProfile("fake",
            ("one", async ctx =>
            {
                cts.Cancel();
                // Wait on the already-cancelled token so the await actually throws.
                await Task.Delay(Timeout.Infinite, cts.Token);
                return await Ok("one");
            }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PublishPackOrchestrator().RunAsync(profile, new ExportContext("src.wav", _tempRoot), cts.Token));
    }

    [Fact]
    public void WriteManifest_CreatesFolderAndIsAtomic()
    {
        var dir = Path.Combine(_tempRoot, "deep", "nested");
        var manifest = new ExportManifest("p", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, true,
            [new ManifestStepResult("s", true)]);

        PublishPackOrchestrator.WriteManifest(dir, manifest);

        Assert.True(File.Exists(Path.Combine(dir, "manifest.json")));
        Assert.False(File.Exists(Path.Combine(dir, "manifest.json.tmp"))); // tmp cleaned up by move
        var read = PublishPackOrchestrator.ReadManifest(Path.Combine(dir, "manifest.json"));
        Assert.Equal("p", read.ProfileId);
    }

    [Fact]
    public async Task RunAsync_SucceededManifestRecordsMeasurements()
    {
        var profile = new FakeProfile("fake",
            ("measure", _ => Task.FromResult(new ManifestStepResult(
                "measure", true, null,
                new Dictionary<string, string> { ["input_i"] = "-23.1" }))));

        var result = await new PublishPackOrchestrator().RunAsync(profile, new ExportContext("src.wav", _tempRoot));

        Assert.Equal("-23.1", result.Manifest.Steps[0].Measurements!["input_i"]);
    }
}

public class PodcastProfilePlanTests
{
    [Fact]
    public void BuildPlan_HasMasterCoverDeliverablesInOrder()
    {
        var profile = new PodcastProfile(new RecordingFfmpegRunner(), "https://example.com/feed");
        var plan = profile.BuildPlan(new ExportContext("merged.wav", "out"));

        Assert.Equal(["master-audio", "cover-art", "deliverables"], plan.Select(s => s.Id));
        Assert.Equal("podcast-mp3", profile.Id);
    }

    [Fact]
    public void BuildPlan_IsPure_BuildingTwiceDoesNotRunAnything()
    {
        var runner = new RecordingFfmpegRunner();
        var profile = new PodcastProfile(runner, "https://example.com/feed");

        profile.BuildPlan(new ExportContext("merged.wav", "out"));
        profile.BuildPlan(new ExportContext("merged.wav", "out"));

        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void Constructor_RejectsBlankFeedUrlAndNullRunner()
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            new PodcastProfile(new RecordingFfmpegRunner(), " "));
        Assert.Throws<ArgumentNullException>(() =>
            new PodcastProfile(null!, "https://example.com/feed"));
    }
}

public class PodcastProfileExecutionTests : IDisposable
{
    private readonly string _tempRoot =
        Path.Combine(Path.GetTempPath(), "an-dist-exec-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort */ }
    }

    private const string MeasureStderr = """
        [Parsed_loudnorm_0 @ 0x1] Input integrated loudness: -23.1 LUFS
        {
                "input_i" : "-23.10",
                "input_tp" : "-5.90",
                "input_lra" : "8.40",
                "input_thresh" : "-33.10"
        }
        """;

    private (string Source, string Out) SetupEpisode(int number = 3, string title = "The Door")
    {
        Directory.CreateDirectory(_tempRoot);
        var source = Path.Combine(_tempRoot, "merged.wav");
        File.WriteAllText(source, "RIFFfake"); // content irrelevant; runner is fake
        var meta = new EpisodeMetadataFile
        {
            Series = "Cafe Between Worlds",
            EpisodeNumber = number,
            Title = title,
            Description = "A door appears.",
            PublishedUtc = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero),
            DurationSeconds = 1200,
        };
        File.WriteAllText(source + ".meta.json", JsonSerializer.Serialize(meta));
        var outDir = Path.Combine(_tempRoot, "pack" + number);
        return (source, outDir);
    }

    [Fact]
    public async Task FullRun_TwoPassLoudnormThenCoverThenDeliverables()
    {
        var (source, outDir) = SetupEpisode();
        var runner = new RecordingFfmpegRunner()
            .OnResult(0, stderr: MeasureStderr)   // measure pass
            .OnResult(0)                            // apply pass (mp3)
            .OnResult(0);                           // cover art
        // apply pass must actually create the mp3 for enclosure length + report checks:
        var profile = new PodcastProfile(new WrappingRunner(runner, onApply: Path.Combine(outDir, "ep03.mp3")),
            "https://example.com/feed");

        var result = await new PublishPackOrchestrator().RunAsync(profile, new ExportContext(source, outDir));

        Assert.True(result.Succeeded, string.Join("; ", result.Manifest.Steps.Where(s => !s.Ok).Select(s => s.Error)));

        // Three ffmpeg calls: measure (print_format=json), apply (loudnorm+mp3), cover.
        Assert.Equal(3, runner.Calls.Count);
        var applyCall = string.Join(' ', runner.Calls[1]);
        Assert.Contains("print_format=json", string.Join(' ', runner.Calls[0]), StringComparison.Ordinal);
        Assert.Contains("measured_I=-23.1", applyCall, StringComparison.Ordinal);
        Assert.Contains("linear=true", applyCall, StringComparison.Ordinal);
        Assert.Contains("ep03.mp3", applyCall, StringComparison.Ordinal);
        Assert.Contains("lavfi", string.Join(' ', runner.Calls[2]), StringComparison.Ordinal); // solid-color fallback

        // Deliverables on disk.
        Assert.True(File.Exists(Path.Combine(outDir, "ep03.mp3")));
        Assert.True(File.Exists(Path.Combine(outDir, "show-notes.md")));
        Assert.True(File.Exists(Path.Combine(outDir, "feed.xml")));
        Assert.True(File.Exists(Path.Combine(outDir, "manifest.json")));

        // Loudness report carries the measured values from pass 1.
        var reportJson = File.ReadAllText(Path.Combine(outDir, "loudness-report.json"));
        Assert.Contains("-23.1", reportJson, StringComparison.Ordinal);
        Assert.Contains("-16", reportJson, StringComparison.Ordinal); // target profile value present

        // Feed references the enclosure with the real file length.
        var feed = File.ReadAllText(Path.Combine(outDir, "feed.xml"));
        Assert.Contains("https://example.com/feed/ep03.mp3", feed, StringComparison.Ordinal);
        var mp3Length = new FileInfo(Path.Combine(outDir, "ep03.mp3")).Length;
        Assert.Contains($"length=\"{mp3Length}\"", feed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MeasurePassFailure_StopsBeforeApply()
    {
        var (source, outDir) = SetupEpisode();
        var runner = new RecordingFfmpegRunner().OnResult(1, stderr: "boom"); // measure fails
        var profile = new PodcastProfile(runner, "https://example.com/feed");

        var result = await new PublishPackOrchestrator().RunAsync(profile, new ExportContext(source, outDir));

        Assert.False(result.Succeeded);
        Assert.Single(runner.Calls); // apply never ran
        Assert.False(result.Manifest.Steps[0].Ok);
        Assert.Contains("Measure pass failed", result.Manifest.Steps[0].Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingMetaSidecar_FailsMasterStep()
    {
        Directory.CreateDirectory(_tempRoot);
        var source = Path.Combine(_tempRoot, "merged.wav");
        File.WriteAllText(source, "RIFFfake"); // no .meta.json
        var profile = new PodcastProfile(new RecordingFfmpegRunner(), "https://example.com/feed");

        var result = await new PublishPackOrchestrator().RunAsync(
            profile, new ExportContext(source, Path.Combine(_tempRoot, "pack")));

        Assert.False(result.Succeeded);
        Assert.Contains("sidecar", result.Manifest.Steps[0].Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SceneImagePresent_UsesImageCoverArgs()
    {
        var (source, outDir) = SetupEpisode(number: 1);
        // Short scene path: long temp paths hit Windows MAX_PATH truncation in native interop.
        var sceneDir = Path.Combine(Path.GetTempPath(), "anscene");
        Directory.CreateDirectory(sceneDir);
        var scene = Path.Combine(sceneDir, "s.png");
        File.WriteAllText(scene, "pngfake");

        var runner = new RecordingFfmpegRunner()
            .OnResult(0, stderr: MeasureStderr)
            .OnResult(0)
            .OnResult(0);
        var profile = new PodcastProfile(
            new WrappingRunner(runner, onApply: Path.Combine(outDir, "ep01.mp3")),
            "https://example.com/feed",
            sceneImagePath: scene);

        var result = await new PublishPackOrchestrator().RunAsync(profile, new ExportContext(source, outDir));
        Assert.True(result.Succeeded);

        // Cover call is the third ffmpeg invocation; it must reference the scene image, not lavfi.
        var coverCall = runner.Calls[2];
        Assert.Contains(scene, coverCall, StringComparer.Ordinal);
        Assert.DoesNotContain(coverCall, a => a == "lavfi");
        Assert.Equal("from-scene-image", result.Manifest.Steps[1].Artifacts![0].Kind);
    }

    [Fact]
    public async Task ShowNotesGeneratorOverridesTemplate()
    {
        var (source, outDir) = SetupEpisode(number: 2, title: "Two");
        var runner = new RecordingFfmpegRunner()
            .OnResult(0, stderr: MeasureStderr)
            .OnResult(0)
            .OnResult(0);
        var profile = new PodcastProfile(
            new WrappingRunner(runner, onApply: Path.Combine(outDir, "ep02.mp3")),
            "https://example.com/feed")
            .WithShowNotesGenerator(new FixedNotes("LLM notes here."));

        var result = await new PublishPackOrchestrator().RunAsync(profile, new ExportContext(source, outDir));
        Assert.True(result.Succeeded);

        var notes = File.ReadAllText(Path.Combine(outDir, "show-notes.md"));
        Assert.Equal("LLM notes here.", notes);
    }

    private sealed class FixedNotes(string notes) : IShowNotesGenerator
    {
        public Task<string?> GenerateAsync(EpisodeMetadata episode, CancellationToken ct = default)
            => Task.FromResult<string?>(notes);
    }

    /// <summary>
    /// Wraps the recording runner so the apply pass (2nd call) materializes the mp3 file,
    /// mimicking ffmpeg's side effect without a real process.
    /// </summary>
    private sealed class WrappingRunner(RecordingFfmpegRunner inner, string? onApply = null)
        : IFfmpegProcessRunner
    {
        private int _call;

        public async Task<FfmpegRunResult> RunAsync(IReadOnlyList<string> argv, CancellationToken ct = default)
        {
            _call++;
            if (_call == 2 && onApply is not null)
            {
                // Apply pass: write the mp3 (also exercises scene-image cover when it is the apply-like call).
                await File.WriteAllTextAsync(onApply, "ID3fake-audio-bytes", ct);
            }

            return await inner.RunAsync(argv, ct);
        }
    }
}