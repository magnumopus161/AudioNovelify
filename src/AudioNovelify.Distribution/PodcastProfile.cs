using System.Globalization;
using System.Text.Json;
using AudioNovelify.Core;

namespace AudioNovelify.Distribution;

/// <summary>
/// The podcast export profile (roadmap M3, distribution brainstorm #2): from the merged/mixed
/// episode wav it produces
/// <list type="bullet">
///   <item><description>master audio: two-pass loudnorm MP3 (-16 LUFS podcast target) with ID3 tags;</description></item>
///   <item><description>cover art: copied from a provided scene image, or a solid-color placeholder via ffmpeg;</description></item>
///   <item><description>deliverables: show-notes.md and a static feed.xml for the series.</description></item>
/// </list>
/// The plan it builds is a plain step sequence, so <see cref="PublishPackOrchestrator"/> runs it
/// and writes manifest.json; nothing in the plan touches the process table directly — ffmpeg
/// goes through the injected <see cref="IFfmpegProcessRunner"/>.
/// </summary>
public sealed class PodcastProfile : IExportProfile
{
    private readonly IFfmpegProcessRunner _runner;
    private readonly string _feedUrl;
    private readonly string _channelDescription;
    private readonly string? _sceneImagePath;
    private readonly string _ffmpegPath;

    /// <param name="runner">ffmpeg process seam (real or test double).</param>
    /// <param name="feedUrl">Public URL the feed will be served from (channel link + enclosure base).</param>
    /// <param name="channelDescription">Series description for the RSS channel.</param>
    /// <param name="sceneImagePath">Optional scene image for cover art; null falls back to solid color.</param>
    /// <param name="ffmpegPath">ffmpeg executable; null or blank resolves from PATH.</param>
    public PodcastProfile(
        IFfmpegProcessRunner runner,
        string feedUrl,
        string channelDescription = "",
        string? sceneImagePath = null,
        string? ffmpegPath = null)
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath;
        ArgumentException.ThrowIfNullOrWhiteSpace(feedUrl);
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _feedUrl = feedUrl;
        _channelDescription = channelDescription ?? string.Empty;
        _sceneImagePath = string.IsNullOrWhiteSpace(sceneImagePath) ? null : sceneImagePath;
    }

    public string Id => "podcast-mp3";

    public string DisplayName => "Podcast (MP3 + RSS feed)";

    /// <summary>Builds the step sequence for one episode export.</summary>
    public IReadOnlyList<ExportStep> BuildPlan(ExportContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // The episode identity comes from a metadata JSON sidecar next to the source wav
        // ("<source>.meta.json"); the orchestrator/UI supplies the output folder. Pure read
        // happens inside the step (IO), the plan shape is fixed here.
        var metaPath = context.SourceAudioPath + ".meta.json";

        return
        [
            new ExportStep("master-audio", "Two-pass loudnorm to MP3 with ID3 tags",
                (ctx, ct) => MasterAudioAsync(ctx, metaPath, ct)),
            new ExportStep("cover-art", "Cover art from scene image or solid-color placeholder",
                (ctx, ct) => CoverArtAsync(ctx, ct)),
            new ExportStep("deliverables", "Show notes + static RSS feed",
                (ctx, ct) => DeliverablesAsync(ctx, metaPath, ct)),
        ];
    }

    private async Task<ManifestStepResult> MasterAudioAsync(
        ExportContext ctx, string metaPath, CancellationToken ct)
    {
        var episode = LoadEpisodeMetadata(metaPath);
        Directory.CreateDirectory(ctx.OutputFolder);
        var mp3Path = Path.Combine(ctx.OutputFolder, $"ep{episode.EpisodeNumber:00}.mp3");

        // Pass 1: measure against the podcast target (-16 LUFS).
        var measureArgs = MasteringProfile.BuildMeasureArgs(_ffmpegPath, ctx.SourceAudioPath);
        var measure = await _runner.RunAsync(measureArgs, ct);
        if (measure.ExitCode != 0)
            return new ManifestStepResult("master-audio", false, Error: $"Measure pass failed (exit={measure.ExitCode}).");

        LoudnessMeasurement measured;
        string rawJson;
        try
        {
            // Same loudnorm measure-JSON convention as Infrastructure's LoudnormCommandBuilder,
            // reimplemented locally to keep this project's dependency graph at Core-only.
            var parsed = ParseLoudnormJson(measure.StdErr);
            measured = new LoudnessMeasurement(parsed.InputI, parsed.InputTp, parsed.InputLra);
            rawJson = parsed.RawJson;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException)
        {
            return new ManifestStepResult("master-audio", false, Error: $"Measure parse failed: {ex.Message}");
        }

        // Pass 2: apply + encode MP3 with ID3 tags.
        var target = MasteringProfile.DefaultTarget;
        var applyArgs = MasteringProfile.BuildApplyArgs(
            _ffmpegPath, ctx.SourceAudioPath, mp3Path, measured, target,
            title: episode.Title,
            artist: episode.Series,
            album: episode.Series,
            episodeNumber: episode.EpisodeNumber);
        var apply = await _runner.RunAsync(applyArgs, ct);
        if (apply.ExitCode != 0 || !File.Exists(mp3Path))
            return new ManifestStepResult("master-audio", false, Error: $"Apply pass failed (exit={apply.ExitCode}).");

        // QC report: loudness-report.json with the measured values.
        var report = new MasteringProfile.LoudnessReport(
            TargetProfile: "podcast",
            TargetIntegratedLufs: target.IntegratedLufs,
            TargetTruePeakDbtp: target.TruePeakDbtp,
            TargetLoudnessRangeLu: target.LoudnessRangeLu,
            MeasuredInputI: measured.InputI,
            MeasuredInputTp: measured.InputTp,
            MeasuredInputLra: measured.InputLra,
            RawMeasurementJson: rawJson);
        var reportPath = Path.Combine(ctx.OutputFolder, "loudness-report.json");
        await File.WriteAllTextAsync(reportPath,
            JsonSerializer.Serialize(report, DistributionJsonOptionsForReport), ct);

        return new ManifestStepResult(
            "master-audio",
            true,
            [new ManifestArtifact("audio", mp3Path)],
            new Dictionary<string, string>
            {
                ["input_i"] = measured.InputI.ToString("0.##", CultureInfo.InvariantCulture),
                ["input_tp"] = measured.InputTp.ToString("0.##", CultureInfo.InvariantCulture),
                ["input_lra"] = measured.InputLra.ToString("0.##", CultureInfo.InvariantCulture),
            });
    }

    private static readonly JsonSerializerOptions DistributionJsonOptionsForReport =
        new(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true };

    private async Task<ManifestStepResult> CoverArtAsync(ExportContext ctx, CancellationToken ct)
    {
        var coverPath = Path.Combine(ctx.OutputFolder, "cover.jpg");
        Directory.CreateDirectory(ctx.OutputFolder);

        IReadOnlyList<string> args;
        var kind = "placeholder";
        if (_sceneImagePath is not null && File.Exists(_sceneImagePath))
        {
            args = PodcastFfmpegCommands.BuildCoverArtFromImageArgs(_ffmpegPath, _sceneImagePath, coverPath);
            kind = "from-scene-image";
        }
        else
        {
            args = PodcastFfmpegCommands.BuildSolidColorCoverArgs(_ffmpegPath, coverPath);
        }

        var result = await _runner.RunAsync(args, ct);
        if (result.ExitCode != 0)
            return new ManifestStepResult("cover-art", false, Error: $"Cover art failed (exit={result.ExitCode}).");

        return new ManifestStepResult("cover-art", true, [new ManifestArtifact(kind, coverPath)]);
    }

    private async Task<ManifestStepResult> DeliverablesAsync(
        ExportContext ctx, string metaPath, CancellationToken ct)
    {
        var episode = LoadEpisodeMetadata(metaPath);
        Directory.CreateDirectory(ctx.OutputFolder);

        // Show notes: LLM generator first (v1: null default -> template fallback).
        var notes = await _notesGenerator.GenerateAsync(episode, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(notes))
            notes = episode.RenderShowNotes();
        var notesPath = Path.Combine(ctx.OutputFolder, "show-notes.md");
        await File.WriteAllTextAsync(notesPath, notes, ct);

        // Static RSS feed for the series: read sibling episode manifests if present so the
        // feed carries one enclosure per rendered episode (v1: single-episode feed when alone).
        var mp3Path = Path.Combine(ctx.OutputFolder, $"ep{episode.EpisodeNumber:00}.mp3");
        var enclosure = new EpisodeMetadata
        {
            Series = episode.Series,
            EpisodeNumber = episode.EpisodeNumber,
            Title = episode.Title,
            Description = episode.Description,
            ShowNotes = episode.ShowNotes,
            PublishedUtc = episode.PublishedUtc,
            EnclosureUrl = BuildEnclosureUrl(episode),
            EnclosureLengthBytes = File.Exists(mp3Path) ? new FileInfo(mp3Path).Length : 0,
            Duration = episode.Duration,
            GuidOverride = episode.GuidOverride,
        };

        var xml = RssFeedGenerator.BuildFeed(episode.Series, _channelDescription, _feedUrl, [enclosure]);
        var feedPath = Path.Combine(ctx.OutputFolder, "feed.xml");
        await File.WriteAllTextAsync(feedPath, xml, ct);

        return new ManifestStepResult(
            "deliverables",
            true,
            [new ManifestArtifact("show-notes", notesPath), new ManifestArtifact("feed", feedPath)]);
    }

    private IShowNotesGenerator _notesGenerator = new NullShowNotesGenerator();

    /// <summary>Optional LLM show-notes generator (follow-up wires LlmGateway); null uses the template.</summary>
    public PodcastProfile WithShowNotesGenerator(IShowNotesGenerator? generator)
    {
        _notesGenerator = generator ?? new NullShowNotesGenerator();
        return this;
    }

    private string BuildEnclosureUrl(EpisodeMetadata episode)
    {
        var baseUrl = _feedUrl.TrimEnd('/');
        return $"{baseUrl}/ep{episode.EpisodeNumber:00}.mp3";
    }

    /// <summary>
    /// Parses ffmpeg loudnorm's measure-pass JSON (print_format=json) from stderr.
    /// Mirrors Infrastructure.Qa.LoudnormCommandBuilder.ParseMeasurement's convention
    /// (last balanced {...} block, string-or-number values) without the cross-project
    /// dependency; kept private because this profile owns its parse surface.
    /// </summary>
    public static (double InputI, double InputTp, double InputLra, string RawJson) ParseLoudnormJson(string stderr)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stderr);

        var start = stderr.LastIndexOf('{');
        var end = stderr.LastIndexOf('}');
        if (start < 0 || end <= start)
            throw new InvalidDataException("No loudnorm JSON found in ffmpeg output.");

        var json = stderr[start..(end + 1)];
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("input_i", out var i) ||
            !root.TryGetProperty("input_tp", out var tp) ||
            !root.TryGetProperty("input_lra", out var lra))
        {
            throw new InvalidDataException("Loudnorm JSON is missing input_i/input_tp/input_lra.");
        }

        return (ReadDouble(i), ReadDouble(tp), ReadDouble(lra), json);
    }

    private static double ReadDouble(JsonElement element) =>
        element.ValueKind == JsonValueKind.String
            ? double.Parse(element.GetString()!, CultureInfo.InvariantCulture)
            : element.GetDouble();

    private static EpisodeMetadata LoadEpisodeMetadata(string metaPath)
    {
        if (!File.Exists(metaPath))
            throw new FileNotFoundException(
                "Episode metadata sidecar not found (expected " + metaPath + ").", metaPath);

        var episode = JsonSerializer.Deserialize<EpisodeMetadataFile>(
            File.ReadAllText(metaPath), DistributionJsonOptionsForReport);
        if (episode is null)
            throw new InvalidDataException("Episode metadata sidecar is empty or invalid.");

        return episode.ToMetadata();
    }
}

/// <summary>On-disk shape of the episode metadata sidecar (&lt;source&gt;.meta.json).</summary>
public sealed class EpisodeMetadataFile
{
    public string Series { get; set; } = "";
    public int EpisodeNumber { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string? ShowNotes { get; set; }
    public DateTimeOffset PublishedUtc { get; set; } = DateTimeOffset.UnixEpoch;
    public double? DurationSeconds { get; set; }
    public string? GuidOverride { get; set; }

    internal EpisodeMetadata ToMetadata() => new()
    {
        Series = Series,
        EpisodeNumber = EpisodeNumber,
        Title = Title,
        Description = Description,
        ShowNotes = ShowNotes,
        PublishedUtc = PublishedUtc,
        Duration = DurationSeconds is { } s ? TimeSpan.FromSeconds(s) : null,
        GuidOverride = GuidOverride,
    };
}