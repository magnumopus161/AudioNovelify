using AudioNovelify.Core;
using AudioNovelify.Distribution;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Qa;
using AudioNovelify.SoundStage;
using AudioNovelify.UI;
using AudioNovelify.Uno.Services;
using AudioNovelify.VisualExport;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class ResultComponent : Component
{
    /// <summary>
    /// Adapts the shared VisualExport FfmpegRunner (throws on non-zero exit)
    /// to the Distribution IFfmpegProcessRunner contract (returns exit codes)
    /// so PodcastProfile records failures as step results in the manifest
    /// instead of throwing them out of the orchestrator.
    /// </summary>
    private sealed class DistributionFfmpegRunner(AudioNovelify.VisualExport.FfmpegRunner inner) : IFfmpegProcessRunner
    {
        public async Task<AudioNovelify.Distribution.FfmpegRunResult> RunAsync(IReadOnlyList<string> argv, CancellationToken ct = default)
        {
            try
            {
                var result = await inner.RunAsync(argv, cancellationToken: ct);
                return new AudioNovelify.Distribution.FfmpegRunResult(result.ExitCode, result.StdOut, result.StdErr);
            }
            catch (AudioNovelify.VisualExport.FfmpegProcessException ex)
            {
                return new AudioNovelify.Distribution.FfmpegRunResult(ex.ExitCode, string.Empty, ex.StderrTail);
            }
        }
    }

    /// <summary>
    /// Writes (or preserves) the episode metadata sidecar the PodcastProfile
    /// requires next to the source wav: "{source}.meta.json". An existing
    /// sidecar is never overwritten (user edits survive re-publish); a missing
    /// one is created from the project name with episode 1.
    /// </summary>
    internal static string EnsureEpisodeMetadata(
        string sourceWavPath,
        string seriesName,
        string title,
        string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceWavPath);
        var metaPath = sourceWavPath + ".meta.json";
        if (File.Exists(metaPath))
            return metaPath;

        var meta = new EpisodeMetadataFile
        {
            Series = string.IsNullOrWhiteSpace(seriesName) ? "AudioNovelify" : seriesName.Trim(),
            EpisodeNumber = 1,
            Title = string.IsNullOrWhiteSpace(title) ? seriesName : title.Trim(),
            Description = description,
            PublishedUtc = DateTimeOffset.UtcNow,
        };
        var json = System.Text.Json.JsonSerializer.Serialize(meta, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
        });
        File.WriteAllText(metaPath, json);
        return metaPath;
    }

    private static async Task<List<(ScriptRow Row, string Wav)>> LoadOrderedWavsAsync(
        AudioNovelify.Uno.Services.AppServices services,
        int projectId)
    {
        var wavDir = services.ProjectWavDir(projectId);
        var rows = await services.Projects.GetScriptRowsAsync(projectId);
        return rows
            .Select(r => (Row: r, Wav: Path.Combine(wavDir, $"chunk_{r.Id:D4}.wav")))
            .Where(p => File.Exists(p.Wav))
            .ToList();
    }

    /// <summary>
    /// Scene-cue fallback: the annotator does not yet persist per-chunk cues, so
    /// every clip gets a null cue (voice-only mixing). When cues do arrive they
    /// ride in as a parallel list and index-align with the rendered clips.
    /// Never throws on short or null cue lists.
    /// </summary>
    internal static IReadOnlyList<SceneCue?> ResolveCues(
        IReadOnlyList<AudioNovelify.Uno.Services.RenderedClip> clips,
        IReadOnlyList<SceneCue?>? annotatorCues)
    {
        ArgumentNullException.ThrowIfNull(clips);
        var cues = new List<SceneCue?>(clips.Count);
        for (var i = 0; i < clips.Count; i++)
            cues.Add(annotatorCues is not null && i < annotatorCues.Count ? annotatorCues[i] : null);
        return cues;
    }

    /// <summary>
    /// Builds scene inputs for video export from rendered clips. Missing scene
    /// images fall back to the placeholder; empty text becomes a minimal label
    /// so the scene builder never throws on render data.
    /// </summary>
    internal static IReadOnlyList<SceneInput> BuildSceneInputs(
        IReadOnlyList<AudioNovelify.Uno.Services.RenderedClip> clips,
        IReadOnlyList<int> durationsMs,
        ISceneImageProvider imageProvider,
        string placeholderImage)
    {
        ArgumentNullException.ThrowIfNull(clips);
        ArgumentNullException.ThrowIfNull(durationsMs);
        ArgumentNullException.ThrowIfNull(imageProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(placeholderImage);
        if (clips.Count != durationsMs.Count)
            throw new ArgumentException(
                $"Clip count ({clips.Count}) must match duration count ({durationsMs.Count}).",
                nameof(durationsMs));

        var chunks = clips
            .Select(c => new ScriptChunk(
                c.RowId, c.Speaker ?? string.Empty, c.Text,
                Emotion: "neutral", Intensity: 0, Instruct: string.Empty, Status: "done"))
            .ToList();
        var starts = Timeline.ComputeStarts(chunks, durationsMs);

        var scenes = new List<SceneInput>(clips.Count);
        for (var i = 0; i < clips.Count; i++)
        {
            var clip = clips[i];
            var image = imageProvider.ResolveImage(clip.RowId);
            if (string.IsNullOrWhiteSpace(image) || !File.Exists(image))
                image = placeholderImage;
            scenes.Add(new SceneInput(
                Text: string.IsNullOrWhiteSpace(clip.Text) ? $"Chunk {clip.RowId}" : clip.Text,
                ImagePath: image,
                StartMs: starts[i],
                DurationMs: Math.Max(1, durationsMs[i]),
                Speaker: clip.Speaker));
        }
        return scenes;
    }

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Result", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        var (renderedCount, setRenderedCount) = UseState(0);
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);
        // Take history (M1): per-chunk QA verdicts from the completed-render pass.
        // Keyed by chunk id; flagged chunks get a badge so a bad take is visible
        // before anyone spends time on mix/export.
        var (qaByChunk, setQaByChunk) = UseState(new Dictionary<int, QaVerdict>());

        // Resolve the project's audio sources: the ACTIVE take's wav when the take
        // store has one recorded (an A/B switch changes what mix/export consume),
        // else the raw chunk render. Used by mix, merge, video and SRT below.
        async Task<List<(ScriptRow Row, string Wav)>> LoadSourcesAsync()
        {
            var rows = (await services.Projects.GetScriptRowsAsync(project.Id)).ToList();
            var resolved = await AudioSourcePlanner.ResolveAsync(
                rows, services.ProjectWavDir(project.Id), services.Takes.ResolveActiveWavPathAsync);
            return resolved.Rows.ToList();
        }

        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadCountAsync()
            {
                try
                {
                    var pairs = await LoadSourcesAsync();
                    if (!disposed)
                        setRenderedCount(pairs.Count);
                }
                catch (Exception ex)
                {
                    if (!disposed)
                        setStatus($"Failed to load rendered audio count: {ex.Message}");
                }
            }
            _ = LoadCountAsync();

            // QA (M1): surface flagged chunks from the completed-render QA pass as
            // they arrive, and load the persisted report so previously flagged
            // chunks stay badged across screen visits.
            void OnQa(int chunkId, QaVerdict? verdict)
            {
                if (disposed || verdict is null || verdict.Status == QaStatus.Ok)
                    return;
                var copy = new Dictionary<int, QaVerdict>(qaByChunk);
                copy[chunkId] = verdict;
                setQaByChunk(copy);
            }
            services.Takes.TakeQaCompleted += OnQa;
            try
            {
                var report = new QaReportStore(services.DataDir).Load();
                var flagged = report
                    .Where(e => e.Verdict.Status != QaStatus.Ok)
                    .ToDictionary(e => e.ChunkId, e => e.Verdict);
                if (flagged.Count > 0 && !disposed)
                    setQaByChunk(flagged);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning($"QA report load failed: {ex.Message}");
            }

            return () =>
            {
                disposed = true;
                services.Takes.TakeQaCompleted -= OnQa;
            };
        }, [project.Id]);

        Task RefreshAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Refreshing...", async () =>
            {
                var pairs = await LoadSourcesAsync();
                setRenderedCount(pairs.Count);
                setStatus($"Refreshed: {pairs.Count} chunk(s) rendered.");
            }, "Refresh failed");

        var safeName = StoragePaths.SanitizeFileName(project.Name, $"project_{project.Id}");
        var exportsDir = services.ProjectExportsDir(project.Id);

        List<AudioNovelify.Uno.Services.RenderedClip> ToClips(List<(ScriptRow Row, string Wav)> pairs) =>
            pairs.Select(p => new AudioNovelify.Uno.Services.RenderedClip(
                p.Row.Id, p.Wav, DurationMs: 0, p.Row.Text, p.Row.Speaker)).ToList();

        Task MixAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Mixing with BGM...", async () =>
            {
                var pairs = await LoadSourcesAsync();
                setRenderedCount(pairs.Count);
                if (pairs.Count == 0)
                {
                    setStatus("No rendered audio yet.");
                    return;
                }

                services.EnsureProjectDirs(project.Id);
                var clips = ToClips(pairs);
                var durations = AudioNovelify.Uno.Services.OutputPlan.ComputeDurationsMs(clips);
                // Cues are not persisted yet: voice-only mix, never crash on missing cues.
                var cues = ResolveCues(clips, annotatorCues: null);
                var tracks = AudioNovelify.Uno.Services.OutputPlan.BuildVoiceTracks(clips, cues, durations);
                var outPath = Path.Combine(exportsDir, $"{safeName}_mixed.wav");
                var library = services.LoadMoodLibrary();
                await Task.Run(() => new AudioMixer(library).Mix(tracks, outPath));
                setStatus($"Mixed to {outPath}.");
            }, "Mix failed");

        Task ExportVideoAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Exporting video (MP4)...", async () =>
            {
                var pairs = await LoadSourcesAsync();
                setRenderedCount(pairs.Count);
                if (pairs.Count == 0)
                {
                    setStatus("No rendered audio yet.");
                    return;
                }

                // Prefer the mixed wav when it exists (BGM included); else the plain merge.
                var mixedWav = Path.Combine(exportsDir, $"{safeName}_mixed.wav");
                var mergedWav = Path.Combine(exportsDir, $"{safeName}.wav");
                var audioWav = File.Exists(mixedWav) ? mixedWav : mergedWav;
                if (!File.Exists(audioWav))
                {
                    setStatus("Run Merge All first.");
                    return;
                }

                services.EnsureProjectDirs(project.Id);
                var clips = ToClips(pairs);
                var durations = AudioNovelify.Uno.Services.OutputPlan.ComputeDurationsMs(clips);

                var imagesDir = services.SceneImagesDir;
                var placeholder = Path.Combine(imagesDir, "placeholder.png");
                if (!File.Exists(placeholder))
                {
                    setStatus("Set an image folder in Setup with a placeholder.png (or per-chunk 0001.png images).");
                    return;
                }

                var imageProvider = new Services.FolderSceneImageProvider(imagesDir, placeholder);
                var scenes = BuildSceneInputs(clips, durations, imageProvider, placeholder);

                var outPath = Path.Combine(exportsDir, $"{safeName}.mp4");
                var service = new VideoExportService(services.Ffmpeg, services.FfmpegLocator);
                var request = new VideoExportRequest(
                    scenes, audioWav, outPath,
                    Options: new VideoExportOptions(outPath, BubbleFontPath: null));

                // Background job: never blocks the UI thread; status updates on completion,
                // errors (timeout, missing ffmpeg, non-zero exit) surface via status text.
                var cts = new CancellationTokenSource();
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var result = await service.ExportAsync(request, cts.Token);
                        setStatus($"Exported {outPath} ({result.Segments.Count} scenes).");
                    }
                    catch (OperationCanceledException)
                    {
                        setStatus("Video export canceled.");
                    }
                    catch (Exception ex)
                    {
                        services.LogError($"Video export failed [project={project.Id}]: {ex}");
                        setStatus($"Video export failed: {ex.Message}");
                    }
                });
                setStatus("Video export running in background — this screen will update when ffmpeg finishes.");
            }, "Video export failed");

        Task MergeAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Merging audio...", async () =>
            {
                var pairs = await LoadSourcesAsync();
                setRenderedCount(pairs.Count);
                if (pairs.Count == 0)
                {
                    setStatus("No rendered audio yet.");
                    return;
                }

                services.EnsureProjectDirs(project.Id);
                var chunks = pairs.Select(p => new ScriptChunk(
                    p.Row.Id, p.Row.Speaker, p.Row.Text, p.Row.Emotion,
                    p.Row.Intensity, p.Row.Instruct, p.Row.Status, p.Row.PauseAfterMs)).ToList();
                var outPath = Path.Combine(exportsDir, $"{safeName}.wav");
                await Task.Run(() => AudioMerger.CombineWithPauses(
                    pairs.Select(p => p.Wav).ToList(), chunks, outPath));
                setStatus($"Merged to {outPath}.");
            }, "Merge failed");

        Task ExportSrtAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Exporting subtitles (SRT)...", async () =>
            {
                var pairs = await LoadSourcesAsync();
                setRenderedCount(pairs.Count);
                if (pairs.Count == 0)
                {
                    setStatus("No rendered audio yet.");
                    return;
                }

                services.EnsureProjectDirs(project.Id);
                var chunks = pairs.Select(p => new ScriptChunk(
                    p.Row.Id, p.Row.Speaker, p.Row.Text, p.Row.Emotion,
                    p.Row.Intensity, p.Row.Instruct, p.Row.Status, p.Row.PauseAfterMs)).ToList();
                var clips = ToClips(pairs);
                // Measured durations from the rendered wavs (file-size estimate, same
                // contract as the merge/mix path); predicted default only when a file is missing.
                var durations = AudioNovelify.Uno.Services.OutputPlan.ComputeDurationsMs(clips);
                var srt = AudioNovelify.Uno.Services.SrtExportPlanner.BuildSrt(chunks, durations);
                var outPath = Path.Combine(exportsDir, $"{safeName}.srt");
                await File.WriteAllBytesAsync(outPath, SrtWriter.ToUtf8Bytes(srt));
                setStatus($"Exported subtitles to {outPath}.");
            }, "SRT export failed");

        Task ExportM4bAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Exporting M4B...", async () =>
            {
                var pairs = await LoadSourcesAsync();
                setRenderedCount(pairs.Count);
                if (pairs.Count == 0)
                {
                    setStatus("No rendered audio yet.");
                    return;
                }

                var mergedWav = Path.Combine(exportsDir, $"{safeName}.wav");
                if (!File.Exists(mergedWav))
                {
                    setStatus("Run Merge All first.");
                    return;
                }

                services.EnsureProjectDirs(project.Id);
                var chapters = pairs.Select(p => ($"Chunk {p.Row.Id}", TimeSpan.Zero)).ToList();
                var outPath = Path.Combine(exportsDir, $"{safeName}.m4b");
                await AudiobookExporter.ToM4bAsync(mergedWav, chapters, outPath);
                setStatus($"Exported {outPath}.");
            }, "M4B failed (is ffmpeg on PATH?)");

        Task ExportAudacityAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Exporting Audacity package...", async () =>
            {
                var pairs = await LoadSourcesAsync();
                setRenderedCount(pairs.Count);
                if (pairs.Count == 0)
                {
                    setStatus("No rendered audio yet.");
                    return;
                }

                services.EnsureProjectDirs(project.Id);
                var map = pairs.GroupBy(p => p.Row.Speaker)
                    .ToDictionary(g => StoragePaths.SanitizeFileName(g.Key, "speaker"), g => g.First().Wav);
                var labels = pairs.Select(p => (p.Row.Speaker, 0, p.Row.Text)).ToList();
                var outPath = Path.Combine(exportsDir, $"{safeName}_audacity.zip");
                await Task.Run(() => AudiobookExporter.WriteAudacityPackage(map, labels, outPath));
                setStatus($"Exported {outPath}.");
            }, "Audacity export failed");

        Task PublishPackAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Publishing podcast pack...", async () =>
            {
                // Prefer the mixed wav (BGM included); else the plain merge.
                var mixedWav = Path.Combine(exportsDir, $"{safeName}_mixed.wav");
                var mergedWav = Path.Combine(exportsDir, $"{safeName}.wav");
                var sourceWav = File.Exists(mixedWav) ? mixedWav : File.Exists(mergedWav) ? mergedWav : null;
                if (sourceWav is null)
                {
                    setStatus("Run Merge All first (a merged or mixed wav is required for the pack).");
                    return;
                }

                services.EnsureProjectDirs(project.Id);

                // Episode metadata sidecar (required by PodcastProfile). Existing
                // sidecars are preserved so user edits survive re-publish.
                EnsureEpisodeMetadata(
                    sourceWav, project.Name, project.Name,
                    project.Description);

                // Cover art: the first scene image in the project's images folder,
                // else the configured scene-images folder's placeholder; null lets
                // PodcastProfile fall back to a solid-color cover.
                var imagesDir = Path.Combine(
                    StoragePaths.ProjectRootDir(services.ProjectsDir, project.Id), "images");
                string? sceneImage = null;
                if (Directory.Exists(imagesDir))
                {
                    sceneImage = Directory.EnumerateFiles(imagesDir)
                        .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                            || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                            || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                            || f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(f => f)
                        .FirstOrDefault();
                }
                if (sceneImage is null && Directory.Exists(services.SceneImagesDir))
                {
                    var placeholder = Path.Combine(services.SceneImagesDir, "placeholder.png");
                    if (File.Exists(placeholder))
                        sceneImage = placeholder;
                }

                var packDir = Path.Combine(exportsDir, "podcast");
                var runner = new DistributionFfmpegRunner(services.Ffmpeg);
                var profile = new PodcastProfile(
                    runner,
                    feedUrl: "https://example.com/placeholder-feed", // v1: replace when a feed host is configured
                    channelDescription: $"{project.Name} — an AudioNovelify production",
                    sceneImagePath: sceneImage);
                var context = new ExportContext(sourceWav, packDir);

                // Background job (same pattern as video export): ffmpeg can take
                // minutes; status updates on completion, failures surface via
                // the manifest's failed step.
                var cts = new CancellationTokenSource();
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var result = await new PublishPackOrchestrator().RunAsync(profile, context, cts.Token);
                        var manifestPath = Path.Combine(packDir, "manifest.json");
                        if (result.Succeeded)
                        {
                            setStatus($"Podcast pack published: {manifestPath}");
                        }
                        else
                        {
                            var failed = result.Manifest.Steps.FirstOrDefault(s => !s.Ok);
                            services.LogError($"Podcast pack failed [project={project.Id}]: step {failed?.StepId}: {failed?.Error}");
                            setStatus($"Podcast pack failed at '{failed?.StepId ?? "?"}': {failed?.Error ?? "unknown"}. See {manifestPath}.");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        setStatus("Podcast pack canceled.");
                    }
                    catch (Exception ex)
                    {
                        services.LogError($"Podcast pack failed [project={project.Id}]: {ex}");
                        setStatus($"Podcast pack failed: {ex.Message}");
                    }
                });
                setStatus("Podcast pack running in background — this screen will update when the orchestrator finishes.");
            }, "Publish pack failed");

        var actions = HStack(8,
            isBusy ? ProgressIndeterminate().Width(100) : Empty(),
            Button("Refresh", () => _ = RefreshAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Merge All", () => _ = MergeAsync()).PrimaryButton().IsEnabled(!isBusy),
            Button("Mix with BGM", () => _ = MixAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Export subtitles (SRT)", () => _ = ExportSrtAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Export video (MP4)", () => _ = ExportVideoAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Open player", () => projectCtx.NavigateTo("player")).SecondaryButton(),
            Button("Publish pack", () => _ = PublishPackAsync()).PrimaryButton().IsEnabled(!isBusy));

        var qaFlagText = qaByChunk.Count > 0
            ? "QA flags: " + string.Join(", ", qaByChunk.OrderBy(kv => kv.Key)
                .Select(kv => "chunk " + kv.Key + " (" + string.Join(", ", kv.Value.Flags) + ")"))
            : null;

        var summaryPanel = StudioUI.Panel(StudioUI.Columns(12,
            (GridSize.Star(1), VStack(4,
                StudioUI.SectionTitle("Rendered Output Summary"),
                StudioUI.MicroText($"Exports directory: {exportsDir}"),
                qaFlagText is not null ? StudioUI.MicroText(qaFlagText) : Empty())),
            (GridSize.Auto, VStack(4,
                StudioUI.Badge($"{renderedCount} chunks ready", renderedCount > 0 ? BadgeTone.Success : BadgeTone.Neutral),
                qaByChunk.Count > 0
                    ? StudioUI.Badge($"{qaByChunk.Count} QA flag(s)", BadgeTone.Warning)
                    : Empty()))));

        Element ExportCard(string title, string stepLabel, BadgeTone badgeTone, string description, Element actionBtn) =>
            StudioUI.Panel(StudioUI.Rows(10,
                (GridSize.Auto, StudioUI.Columns(8,
                    (GridSize.Star(1), StudioUI.CardTitle(title)),
                    (GridSize.Auto, StudioUI.Badge(stepLabel, badgeTone)))),
                (GridSize.Star(1), StudioUI.MutedText(description)),
                (GridSize.Auto, actionBtn)));

        var pipelineCards = StudioUI.Columns(14,
            (GridSize.Star(1), ExportCard(
                "Master WAV",
                "Step 1",
                BadgeTone.Accent,
                "Concatenate all rendered chunks with chapter pause timings into a single lossless master track.",
                Button("Merge All", () => _ = MergeAsync()).PrimaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy))),
            (GridSize.Star(1), ExportCard(
                "BGM Mix",
                "Step 1b",
                BadgeTone.Neutral,
                "Mix the rendered chunks with background music from the BGM library (voice-only when cues or assets are missing). Writes {name}_mixed.wav next to the merge.",
                Button("Mix with BGM", () => _ = MixAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy))),
            (GridSize.Star(1), ExportCard(
                "Subtitles (SRT)",
                "Step 1c",
                BadgeTone.Neutral,
                "Speaker-labelled .srt sidecar beside the merged audio, timed from the rendered wav durations and the same pause rules as the merge.",
                Button("Export subtitles (SRT)", () => _ = ExportSrtAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy))),
            (GridSize.Star(1), ExportCard(
                "Audiobook M4B",
                "Step 2",
                BadgeTone.Neutral,
                "Package the merged WAV into a chaptered AAC M4B audiobook file via ffmpeg.",
                Button("Export M4B", () => _ = ExportM4bAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy))),
            (GridSize.Star(1), ExportCard(
                "Audacity Bundle",
                "Step 2",
                BadgeTone.Neutral,
                "Bundle per-speaker WAV stems with label tracks and a project.lof archive for editing.",
                Button("Export Audacity", () => _ = ExportAudacityAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy))),
            (GridSize.Star(1), ExportCard(
                "Video (MP4)",
                "Step 3",
                BadgeTone.Neutral,
                "Slideshow MP4 from scene images and the mixed (or merged) narration. Runs ffmpeg in the background; set the image folder and ffmpeg path in Setup.",
                Button("Export video (MP4)", () => _ = ExportVideoAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy))),
            (GridSize.Star(1), ExportCard(
                "Podcast Pack",
                "Step 4",
                BadgeTone.Accent,
                "Two-pass loudnorm MP3 (-16 LUFS) with ID3 tags, cover art from the scene images, show notes, a static RSS feed, and a manifest. Runs in the background; the pack lands in the exports folder's podcast subfolder.",
                Button("Publish pack", () => _ = PublishPackAsync()).PrimaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy))));

        return StudioUI.ProjectWorkspacePage(
            projectCtx,
            project,
            "Result",
            "Merge rendered chunks into WAV, mix BGM, package M4B chapters, export subtitles, a video slideshow, or an Audacity bundle.",
            actions,
            status,
            VStack(16, summaryPanel, pipelineCards),
            maxWidth: 1000);
    }
}
