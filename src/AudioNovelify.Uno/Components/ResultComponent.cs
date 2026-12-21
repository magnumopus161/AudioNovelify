using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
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

        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadCountAsync()
            {
                try
                {
                    var pairs = await LoadOrderedWavsAsync(services, project.Id);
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
            return () => disposed = true;
        }, [project.Id]);

        Task RefreshAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Refreshing...", async () =>
            {
                var pairs = await LoadOrderedWavsAsync(services, project.Id);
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
                var pairs = await LoadOrderedWavsAsync(services, project.Id);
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
                var pairs = await LoadOrderedWavsAsync(services, project.Id);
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
                var pairs = await LoadOrderedWavsAsync(services, project.Id);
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
                var pairs = await LoadOrderedWavsAsync(services, project.Id);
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
                var pairs = await LoadOrderedWavsAsync(services, project.Id);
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
                var pairs = await LoadOrderedWavsAsync(services, project.Id);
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

        var actions = HStack(8,
            isBusy ? ProgressIndeterminate().Width(100) : Empty(),
            Button("Refresh", () => _ = RefreshAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Merge All", () => _ = MergeAsync()).PrimaryButton().IsEnabled(!isBusy),
            Button("Mix with BGM", () => _ = MixAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Export subtitles (SRT)", () => _ = ExportSrtAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Export video (MP4)", () => _ = ExportVideoAsync()).SecondaryButton().IsEnabled(!isBusy));

        var summaryPanel = StudioUI.Panel(StudioUI.Columns(12,
            (GridSize.Star(1), VStack(4,
                StudioUI.SectionTitle("Rendered Output Summary"),
                StudioUI.MicroText($"Exports directory: {exportsDir}"))),
            (GridSize.Auto, StudioUI.Badge($"{renderedCount} chunks ready", renderedCount > 0 ? BadgeTone.Success : BadgeTone.Neutral))));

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
                Button("Export video (MP4)", () => _ = ExportVideoAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy))));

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
