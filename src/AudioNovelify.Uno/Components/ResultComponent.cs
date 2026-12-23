using AudioNovelify.Core;
using AudioNovelify.Distribution;
using AudioNovelify.ExportKit;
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

    private static IEnumerable<string> ImageFiles(string dir) =>
        Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir)
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp")
                .OrderBy(f => f)
            : [];

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Result", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        var (renderedCount, setRenderedCount) = UseState(0);
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);
        var (feedUrl, setFeedUrl) = UseState("");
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

        // Mirror the project's export job (it outlives this page) and load its feed URL.
        UseEffect(() =>
        {
            var job = ExportJob.For(project.Id);
            void OnJobChanged()
            {
                setStatus(job.Status);
                setIsBusy(job.IsRunning);
            }
            job.Changed += OnJobChanged;
            OnJobChanged();
            try
            {
                setFeedUrl(PodcastFeedSettings.Load(
                    StoragePaths.ProjectRootDir(services.ProjectsDir, project.Id)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                setStatus($"Failed to load feed URL: {ex.Message}");
            }
            return () => job.Changed -= OnJobChanged;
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

        var mergedWavPath = Path.Combine(exportsDir, $"{safeName}.wav");
        var mixedWavPath = Path.Combine(exportsDir, $"{safeName}_mixed.wav");
        var srtPath = Path.Combine(exportsDir, $"{safeName}.srt");
        var m4bPath = Path.Combine(exportsDir, $"{safeName}.m4b");
        var audacityPath = Path.Combine(exportsDir, $"{safeName}_audacity.zip");
        var videoPath = Path.Combine(exportsDir, $"{safeName}.mp4");
        var packDir = Path.Combine(exportsDir, "podcast");
        var packManifest = Path.Combine(packDir, "manifest.json");
        var projectRoot = StoragePaths.ProjectRootDir(services.ProjectsDir, project.Id);
        var projectImagesDir = Path.Combine(projectRoot, "images");
        var placeholderImage = Path.Combine(services.SceneImagesDir, "placeholder.png");

        // The mixed wav (BGM included) wins over the plain merge when it exists.
        string? NarrationWav() =>
            File.Exists(mixedWavPath) ? mixedWavPath : File.Exists(mergedWavPath) ? mergedWavPath : null;

        static List<ScriptChunk> ToChunks(List<(ScriptRow Row, string Wav)> pairs) =>
            pairs.Select(p => new ScriptChunk(
                p.Row.Id, p.Row.Speaker, p.Row.Text, p.Row.Emotion,
                p.Row.Intensity, p.Row.Instruct, p.Row.Status, p.Row.PauseAfterMs)).ToList();

        // ---- Producers: each writes its output atomically and honors cancellation. ----

        Task MergeToAsync(List<(ScriptRow Row, string Wav)> pairs, CancellationToken ct) =>
            AtomicOutput.ProduceAsync(mergedWavPath, tmp => Task.Run(() => AudioMerger.CombineWithPauses(
                pairs.Select(p => p.Wav).ToList(), ToChunks(pairs), tmp, cancellationToken: ct), ct), ct);

        Task MixToAsync(List<(ScriptRow Row, string Wav)> pairs, CancellationToken ct)
        {
            var clips = ToClips(pairs);
            var durations = AudioNovelify.Uno.Services.OutputPlan.ComputeDurationsMs(clips);
            // Cues are not persisted yet: voice-only mix, never crash on missing cues.
            var cues = ResolveCues(clips, annotatorCues: null);
            var tracks = AudioNovelify.Uno.Services.OutputPlan.BuildVoiceTracks(clips, cues, durations);
            var library = services.LoadMoodLibrary();
            return AtomicOutput.ProduceAsync(mixedWavPath,
                tmp => Task.Run(() => new AudioMixer(library).Mix(tracks, tmp, ct), ct), ct);
        }

        Task SrtToAsync(List<(ScriptRow Row, string Wav)> pairs, CancellationToken ct)
        {
            // Measured durations from the rendered wavs (file-size estimate, same
            // contract as the merge/mix path); predicted default only when a file is missing.
            var durations = AudioNovelify.Uno.Services.OutputPlan.ComputeDurationsMs(ToClips(pairs));
            var srt = AudioNovelify.Uno.Services.SrtExportPlanner.BuildSrt(ToChunks(pairs), durations);
            return AtomicOutput.ProduceAsync(srtPath,
                tmp => File.WriteAllBytesAsync(tmp, SrtWriter.ToUtf8Bytes(srt), ct), ct);
        }

        Task M4bToAsync(List<(ScriptRow Row, string Wav)> pairs, CancellationToken ct)
        {
            var chapters = AudioNovelify.Uno.Services.SrtExportPlanner.PlanChapters(
                ToChunks(pairs),
                AudioNovelify.Uno.Services.OutputPlan.ComputeDurationsMs(ToClips(pairs)),
                pairs.Select(p => p.Row.ChapterIndex).ToList(),
                project.Name);
            return AtomicOutput.ProduceAsync(m4bPath,
                tmp => AudiobookExporter.ToM4bAsync(mergedWavPath, chapters, tmp, cancellationToken: ct), ct);
        }

        Task AudacityToAsync(List<(ScriptRow Row, string Wav)> pairs, CancellationToken ct)
        {
            var map = pairs.GroupBy(p => p.Row.Speaker)
                .ToDictionary(g => StoragePaths.SanitizeFileName(g.Key, "speaker"), g => g.First().Wav);
            var labels = pairs.Select(p => (p.Row.Speaker, 0, p.Row.Text)).ToList();
            return AtomicOutput.ProduceAsync(audacityPath,
                tmp => Task.Run(() => AudiobookExporter.WriteAudacityPackage(map, labels, tmp, ct), ct), ct);
        }

        Task VideoToAsync(List<(ScriptRow Row, string Wav)> pairs, CancellationToken ct)
        {
            var audioWav = NarrationWav() ?? throw new InvalidOperationException("Run Merge All first.");
            var clips = ToClips(pairs);
            var durations = AudioNovelify.Uno.Services.OutputPlan.ComputeDurationsMs(clips);
            var imageProvider = new Services.FolderSceneImageProvider(services.SceneImagesDir, placeholderImage);
            var scenes = BuildSceneInputs(clips, durations, imageProvider, placeholderImage);
            var service = new VideoExportService(services.Ffmpeg, services.FfmpegLocator);
            return AtomicOutput.ProduceAsync(videoPath, async tmp =>
            {
                var request = new VideoExportRequest(
                    scenes, audioWav, tmp, Options: new VideoExportOptions(tmp, BubbleFontPath: null));
                var result = await Task.Run(() => service.ExportAsync(request, ct), ct);
                File.Delete(result.ConcatListPath);
            }, ct);
        }

        async Task PodcastToAsync(string url, CancellationToken ct)
        {
            var sourceWav = NarrationWav() ?? throw new InvalidOperationException(
                "Run Merge All first (a merged or mixed wav is required for the pack).");

            // Episode metadata sidecar (required by PodcastProfile). Existing
            // sidecars are preserved so user edits survive re-publish.
            EnsureEpisodeMetadata(sourceWav, project.Name, project.Name, project.Description);

            // Cover art: the first scene image in the project's images folder, else the
            // configured placeholder; null lets PodcastProfile use a solid-color cover.
            var sceneImage = ImageFiles(projectImagesDir).FirstOrDefault()
                ?? (File.Exists(placeholderImage) ? placeholderImage : null);

            var profile = new PodcastProfile(
                new DistributionFfmpegRunner(services.Ffmpeg),
                feedUrl: url,
                channelDescription: $"{project.Name} — an AudioNovelify production",
                sceneImagePath: sceneImage,
                ffmpegPath: services.FfmpegLocator.FindFfmpeg());

            // Built in a staging folder so a cancel or failure keeps the last good pack.
            var staging = packDir + ".partial";
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
            var result = await Task.Run(() => new PublishPackOrchestrator()
                .RunAsync(profile, new ExportContext(sourceWav, staging), ct), ct);
            if (!result.Succeeded)
            {
                var failed = result.Manifest.Steps.FirstOrDefault(s => !s.Ok);
                throw new InvalidOperationException(
                    $"Podcast pack failed at '{failed?.StepId ?? "?"}': {failed?.Error ?? "unknown"}. See {Path.Combine(staging, "manifest.json")}.");
            }

            ct.ThrowIfCancellationRequested();
            // manifest.json records absolute artifact paths: point them at the final folder.
            static string JsonText(string path) => System.Text.Json.JsonEncodedText.Encode(path).ToString();
            var stagedManifest = Path.Combine(staging, "manifest.json");
            var manifest = File.ReadAllText(stagedManifest);
            File.WriteAllText(stagedManifest, manifest.Replace(JsonText(staging), JsonText(packDir)));
            Directory.CreateDirectory(packDir);
            foreach (var file in Directory.GetFiles(staging))
                File.Move(file, Path.Combine(packDir, Path.GetFileName(file)), overwrite: true);
            Directory.Delete(staging, recursive: true);
        }

        // ---- Actions ----

        // Common shell: one cancellable job per project, over the currently rendered chunks.
        Task ExportOneAsync(
            string busyStatus,
            string errorPrefix,
            Func<List<(ScriptRow Row, string Wav)>, CancellationToken, Task<string>> export) =>
            ExportJob.For(project.Id).RunAsync(
                busyStatus,
                async (_, ct) =>
                {
                    var pairs = await LoadSourcesAsync();
                    setRenderedCount(pairs.Count);
                    if (pairs.Count == 0)
                        return "No rendered audio yet.";

                    services.EnsureProjectDirs(project.Id);
                    return await export(pairs, ct);
                },
                ex => services.LogError($"{errorPrefix} [project={project.Id}]: {ex}"),
                errorPrefix);

        Task MergeAsync() => ExportOneAsync("Merging audio...", "Merge failed", async (pairs, ct) =>
        {
            await MergeToAsync(pairs, ct);
            return $"Merged to {mergedWavPath}.";
        });

        Task MixAsync() => ExportOneAsync("Mixing with BGM...", "Mix failed", async (pairs, ct) =>
        {
            await MixToAsync(pairs, ct);
            return $"Mixed to {mixedWavPath}.";
        });

        Task ExportSrtAsync() => ExportOneAsync("Exporting subtitles (SRT)...", "SRT export failed", async (pairs, ct) =>
        {
            await SrtToAsync(pairs, ct);
            return $"Exported subtitles to {srtPath}.";
        });

        Task ExportM4bAsync() => ExportOneAsync("Exporting M4B...", "M4B failed (is ffmpeg on PATH?)", async (pairs, ct) =>
        {
            if (!File.Exists(mergedWavPath))
                return "Run Merge All first.";
            await M4bToAsync(pairs, ct);
            return $"Exported {m4bPath}.";
        });

        Task ExportAudacityAsync() => ExportOneAsync("Exporting Audacity package...", "Audacity export failed", async (pairs, ct) =>
        {
            await AudacityToAsync(pairs, ct);
            return $"Exported {audacityPath}.";
        });

        Task ExportVideoAsync() => ExportOneAsync("Exporting video (MP4)...", "Video export failed", async (pairs, ct) =>
        {
            if (NarrationWav() is null)
                return "Run Merge All first.";
            if (!File.Exists(placeholderImage))
                return "Set an image folder in Setup with a placeholder.png (or per-chunk 0001.png images).";
            await VideoToAsync(pairs, ct);
            return $"Exported {videoPath}.";
        });

        Task PublishPackAsync() => ExportOneAsync("Publishing podcast pack...", "Publish pack failed", async (_, ct) =>
        {
            if (!PodcastFeedSettings.IsValid(feedUrl))
                return "Publish pack needs your feed address: enter it in the Podcast feed URL box first.";
            await PodcastToAsync(feedUrl.Trim(), ct);
            return $"Podcast pack published: {packManifest}";
        });

        // Everything that changes what an export would contain; a different value re-runs all steps.
        string Fingerprint(List<(ScriptRow Row, string Wav)> pairs, string url)
        {
            static string Stamp(string path)
            {
                var info = new FileInfo(path);
                return info.Exists ? $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : path;
            }

            var parts = new List<string> { url, project.Name, project.Description };
            parts.AddRange(pairs.Select(p =>
                $"{Stamp(p.Wav)}|{p.Row.Speaker}|{p.Row.Text}|{p.Row.PauseAfterMs}"));
            parts.AddRange(ImageFiles(projectImagesDir).Concat(ImageFiles(services.SceneImagesDir)).Select(Stamp));
            if (Directory.Exists(services.BgmLibraryDir))
                parts.AddRange(Directory.EnumerateFiles(services.BgmLibraryDir).OrderBy(f => f).Select(Stamp));
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(string.Join('\n', parts))));
        }

        Task ExportAllAsync() => ExportOneAsync("Export all: preparing...", "Export all failed", async (pairs, ct) =>
        {
            var url = feedUrl.Trim();
            var notes = new List<string>();
            var steps = new List<ExportStepSpec>
            {
                new("merge", "Merging audio", mergedWavPath, t => MergeToAsync(pairs, t)),
                new("mix", "Mixing with BGM", mixedWavPath, t => MixToAsync(pairs, t)),
                new("srt", "Writing subtitles", srtPath, t => SrtToAsync(pairs, t)),
                new("audacity", "Packaging Audacity bundle", audacityPath, t => AudacityToAsync(pairs, t)),
                new("m4b", "Encoding M4B", m4bPath, t => M4bToAsync(pairs, t)),
            };
            if (File.Exists(placeholderImage))
                steps.Add(new("video", "Rendering video", videoPath, t => VideoToAsync(pairs, t)));
            else
                notes.Add("Video skipped (no placeholder.png in the scene image folder).");
            if (PodcastFeedSettings.IsValid(url))
                steps.Add(new("podcast", "Building podcast pack", packManifest, t => PodcastToAsync(url, t)));
            else
                notes.Add("Podcast pack skipped (no feed URL).");

            var run = await ResumableExport.RunAsync(
                Path.Combine(exportsDir, ".export-state"),
                Fingerprint(pairs, url),
                steps,
                ExportJob.For(project.Id).ReportProgress,
                ct);

            var done = run.Results.Count(r => r.Status == ExportTaskStatus.Completed);
            var reused = run.Results.Count(r => r.Status == ExportTaskStatus.Skipped);
            var summary = $"{done} built, {reused} already up to date, of {steps.Count}.";
            var failure = run.Results.FirstOrDefault(r => r.Status == ExportTaskStatus.Failed);
            if (failure is not null)
            {
                services.LogError($"Export all failed [project={project.Id}]: {failure.TaskId}: {failure.Error}");
                return $"Export all failed at '{failure.TaskId}': {failure.Error} {summary} Run Export all again to resume.";
            }

            if (run.Cancelled)
                return $"Export all canceled. {summary} Run Export all again to resume.";
            return string.Join(" ", new[] { $"Export all finished: {summary}" }.Concat(notes));
        });

        void ChangeFeedUrl(string url)
        {
            setFeedUrl(url);
            try
            {
                PodcastFeedSettings.Save(projectRoot, url);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                setStatus($"Failed to save feed URL: {ex.Message}");
            }
        }

        var actions = StudioUI.Wrap(8, 8,
            isBusy ? ProgressIndeterminate().Width(100).VAlign(VerticalAlignment.Center) : Empty(),
            isBusy
                ? Button("Cancel export", () => ExportJob.For(project.Id).Cancel()).DangerButton()
                : Empty(),
            Button("Export all", () => _ = ExportAllAsync()).PrimaryButton().IsEnabled(!isBusy),
            Button("Refresh", () => _ = RefreshAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Merge All", () => _ = MergeAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Mix with BGM", () => _ = MixAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Export subtitles (SRT)", () => _ = ExportSrtAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Export video (MP4)", () => _ = ExportVideoAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Open player", () => projectCtx.NavigateTo("player")).SecondaryButton(),
            Button("Publish pack", () => _ = PublishPackAsync()).SecondaryButton().IsEnabled(!isBusy));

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

        var feedPanel = StudioUI.Panel(VStack(6,
            TextBox(feedUrl, ChangeFeedUrl, placeholderText: "https://your-host.com/podcast", header: "Podcast feed URL").StudioInput(),
            StudioUI.MicroText(PodcastFeedSettings.IsValid(feedUrl)
                ? "The podcast pack's RSS feed links episodes under this address."
                : "Required for the podcast pack: the public http(s) address where you will upload it.")));

        Element ExportCard(string title, string stepLabel, BadgeTone badgeTone, string description, Element actionBtn) =>
            StudioUI.Panel(StudioUI.Rows(10,
                (GridSize.Auto, StudioUI.Columns(8,
                    (GridSize.Star(1), StudioUI.CardTitle(title)),
                    (GridSize.Auto, StudioUI.Badge(stepLabel, badgeTone)))),
                (GridSize.Star(1), StudioUI.MutedText(description)),
                (GridSize.Auto, actionBtn)))
                .Flex(grow: 1, shrink: 1, basis: 220);

        var pipelineCards = StudioUI.Wrap(14, 14,
            ExportCard(
                "Master WAV",
                "Step 1",
                BadgeTone.Accent,
                "Concatenate all rendered chunks with chapter pause timings into a single lossless master track.",
                Button("Merge All", () => _ = MergeAsync()).PrimaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy)),
            ExportCard(
                "BGM Mix",
                "Step 1b",
                BadgeTone.Neutral,
                "Mix the rendered chunks with background music from the BGM library (voice-only when cues or assets are missing). Writes {name}_mixed.wav next to the merge.",
                Button("Mix with BGM", () => _ = MixAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy)),
            ExportCard(
                "Subtitles (SRT)",
                "Step 1c",
                BadgeTone.Neutral,
                "Speaker-labelled .srt sidecar beside the merged audio, timed from the rendered wav durations and the same pause rules as the merge.",
                Button("Export subtitles (SRT)", () => _ = ExportSrtAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy)),
            ExportCard(
                "Audiobook M4B",
                "Step 2",
                BadgeTone.Neutral,
                "Package the merged WAV into a chaptered AAC M4B audiobook file via ffmpeg.",
                Button("Export M4B", () => _ = ExportM4bAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy)),
            ExportCard(
                "Audacity Bundle",
                "Step 2",
                BadgeTone.Neutral,
                "Bundle per-speaker WAV stems with label tracks and a project.lof archive for editing.",
                Button("Export Audacity", () => _ = ExportAudacityAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy)),
            ExportCard(
                "Video (MP4)",
                "Step 3",
                BadgeTone.Neutral,
                "Slideshow MP4 from scene images and the mixed (or merged) narration. Uses ffmpeg; set the image folder and ffmpeg path in Setup.",
                Button("Export video (MP4)", () => _ = ExportVideoAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy)),
            ExportCard(
                "Podcast Pack",
                "Step 4",
                BadgeTone.Accent,
                "Two-pass loudnorm MP3 (-16 LUFS) with ID3 tags, cover art from the scene images, show notes, a static RSS feed, and a manifest. The pack lands in the exports folder's podcast subfolder. Needs the feed URL above.",
                Button("Publish pack", () => _ = PublishPackAsync()).PrimaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy)));

        return StudioUI.ProjectWorkspacePage(
            projectCtx,
            project,
            "Result",
            "Merge rendered chunks into WAV, mix BGM, package M4B chapters, export subtitles, a video slideshow, or an Audacity bundle.",
            actions,
            status,
            VStack(16, summaryPanel, feedPanel, pipelineCards),
            maxWidth: 1000);
    }
}
