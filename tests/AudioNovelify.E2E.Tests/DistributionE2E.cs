using AudioNovelify.Distribution;
using Xunit;
using Xunit.Abstractions;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// Distribution end-to-end from a synthetic episode: RssFeedGenerator feed,
/// episode metadata (show notes), and the full PodcastProfile publish-pack
/// run through the orchestrator with a fake ffmpeg runner, asserting every
/// artifact: ep01.mp3, cover.jpg, loudness-report.json, show-notes.md,
/// feed.xml and manifest.json. No real ffmpeg, no network.
/// </summary>
public sealed class DistributionE2E(ITestOutputHelper output)
{
    /// <summary>
    /// Fake ffmpeg runner: succeeds every invocation and materializes the
    /// output files the profile expects (mp3 on the apply pass, cover.jpg on
    /// the cover pass), printing realistic loudnorm JSON on the measure pass.
    /// </summary>
    private sealed class FakeRunner : IFfmpegProcessRunner
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<FfmpegRunResult> RunAsync(IReadOnlyList<string> argv, CancellationToken ct = default)
        {
            Calls.Add(argv);

            // The measure pass writes to null; it must return the loudnorm JSON.
            if (argv.Contains("-f") && argv.Contains("null"))
            {
                return Task.FromResult(new FfmpegRunResult(0, "",
                    "{\n\t\"input_i\" : \"-24.30\",\n\t\"input_tp\" : \"-5.10\",\n\t\"input_lra\" : \"7.80\"\n}"));
            }

            // Any other pass: materialize the last argv element if it looks like a file.
            var output = argv.LastOrDefault() ?? "";
            if (!string.IsNullOrWhiteSpace(output) &&
                (output.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
                 output.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                File.WriteAllBytes(output, [0x49, 0x44, 0x33, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00]); // fake "ID3"
            }

            return Task.FromResult(new FfmpegRunResult(0, "", ""));
        }
    }

    [Fact]
    public async Task SyntheticEpisode_ProducesFeedMetadataAndManifest()
    {
        var workDir = Path.Combine(Path.GetTempPath(), "AudioNovelifyE2E", "distribution-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        // ---- Synthetic episode: source wav + metadata sidecar ----
        var sourceWav = SyntheticAudio.WriteSpeechLikeWav(workDir, "episode-master.wav",
            "Welcome to the harbor chronicles, where every tide tells a story and every story keeps a secret.");
        var meta = new EpisodeMetadataFile
        {
            Series = "Harbor Chronicles",
            EpisodeNumber = 1,
            Title = "The First Tide",
            Description = "A storm, a lighthouse, and a promise nobody believed.",
            ShowNotes = "In this episode: Minh meets Lan on the rooftop as the storm arrives.",
            PublishedUtc = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
            DurationSeconds = 62.5,
        };
        var metaPath = sourceWav + ".meta.json";
        await File.WriteAllTextAsync(metaPath,
            System.Text.Json.JsonSerializer.Serialize(meta, new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
            }));

        // ---- Feed + metadata assertions (pure generators) ----
        var episode = new EpisodeMetadata
        {
            Series = "Harbor Chronicles",
            EpisodeNumber = 1,
            Title = "The First Tide",
            Description = "A storm, a lighthouse, and a promise nobody believed.",
            PublishedUtc = meta.PublishedUtc,
            EnclosureUrl = "https://cdn.example.invalid/harbor/ep01.mp3",
            EnclosureLengthBytes = 123_456,
            Duration = TimeSpan.FromSeconds(62.5),
        };

        var feed = RssFeedGenerator.BuildFeed(
            "Harbor Chronicles",
            "Audio dramas from the harbor.",
            "https://cdn.example.invalid/harbor",
            [episode]);
        Assert.Contains("<rss", feed);
        Assert.Contains("Harbor Chronicles", feed);
        Assert.Contains("ep01.mp3", feed);
        Assert.Contains("123456", feed); // enclosure length
        Assert.Contains("<itunes:duration>01:02</itunes:duration>", feed); // 62.5 s floored -> MM:SS
        Assert.Contains("<enclosure", feed);

        var showNotes = episode.RenderShowNotes();
        Assert.Contains("The First Tide", showNotes);
        Assert.Contains("Harbor Chronicles", showNotes);

        // ---- Full publish-pack run through the orchestrator ----
        var outputFolder = Path.Combine(workDir, "pack");
        var runner = new FakeRunner();
        var profile = new PodcastProfile(runner, "https://cdn.example.invalid/harbor", "Audio dramas from the harbor.");
        var orchestrator = new PublishPackOrchestrator();

        var result = await orchestrator.RunAsync(
            profile,
            new ExportContext(sourceWav, outputFolder));

        if (!result.Succeeded)
        {
            foreach (var step in result.Manifest.Steps)
                output.WriteLine($"step {step.StepId}: ok={step.Ok} error={step.Error ?? "-"}");
        }
        Assert.True(result.Succeeded);
        Assert.Equal("podcast-mp3", result.Manifest.ProfileId);
        Assert.Equal(3, result.Manifest.Steps.Count);
        Assert.All(result.Manifest.Steps, s => Assert.True(s.Ok, $"step {s.StepId} failed: {s.Error}"));

        // Artifacts on disk.
        var mp3 = Path.Combine(outputFolder, "ep01.mp3");
        var cover = Path.Combine(outputFolder, "cover.jpg");
        var loudnessReport = Path.Combine(outputFolder, "loudness-report.json");
        var notesPath = Path.Combine(outputFolder, "show-notes.md");
        var feedPath = Path.Combine(outputFolder, "feed.xml");
        var manifestPath = Path.Combine(outputFolder, "manifest.json");

        foreach (var artifact in new[] { mp3, cover, loudnessReport, notesPath, feedPath, manifestPath })
            Assert.True(File.Exists(artifact), $"missing artifact: {artifact}");

        Assert.True(new FileInfo(mp3).Length > 0);
        Assert.True(new FileInfo(cover).Length > 0);

        // Loudness report carries the measured values from the fake measure pass.
        var reportText = await File.ReadAllTextAsync(loudnessReport);
        Assert.Contains("-24.3", reportText);
        Assert.Contains("-5.1", reportText);

        // Feed written by the run references the episode enclosure.
        var feedText = await File.ReadAllTextAsync(feedPath);
        Assert.Contains("ep01.mp3", feedText);
        Assert.Contains("The First Tide", feedText);

        // Manifest round-trips through the reader.
        var reloaded = PublishPackOrchestrator.ReadManifest(manifestPath);
        Assert.True(reloaded.Succeeded);
        Assert.Equal(result.Manifest.Steps.Count, reloaded.Steps.Count);
        Assert.Contains(reloaded.Steps, s => s.StepId == "master-audio" && s.Ok);

        // ffmpeg seams were actually exercised.
        // 3 calls: measure + apply (master-audio) + solid-color cover (deliverables spawns none).
        Assert.Equal(3, runner.Calls.Count);

        output.WriteLine($"Distribution E2E complete: {6} artifacts in {outputFolder}, {runner.Calls.Count} ffmpeg invocations faked.");
    }
}