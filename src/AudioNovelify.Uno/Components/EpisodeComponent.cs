using AudioNovelify.CostStudio;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

/// <summary>
/// One-click episode page (ROADMAP M2). Picks the active project's stage plan
/// (BGM / images / video toggles), shows a cost-preflight confirm dialog before any
/// spend (TTS chars, LLM sections, image count, estimated USD vs the monthly cap),
/// runs the <see cref="EpisodeRunner"/> with per-stage progress and a cancel button,
/// and lists the outputs ({name}_mixed.wav, images dir, mp4, srt) with open-file
/// affordances. The cost cap comes from the shared CostLedger JSONL; a Deny verdict
/// blocks the run and a Warn verdict shows in the dialog before the user confirms.
/// </summary>
public sealed class EpisodeComponent : Component
{
    // Monthly spend cap (USD) for the episode cost gate. 0 disables the cap check;
    // stored beside the config so the Setup surface can edit it later without a
    // schema change (kept component-local in v1 per the no-shared-edit rule).
    private const double DefaultMonthlyCapUsd = 25.0;

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Episode", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        // --- Stage toggles ---
        var (bgmOn, setBgmOn) = UseState(true);
        var (imagesOn, setImagesOn) = UseState(true);
        var (videoOn, setVideoOn) = UseState(true);

        // --- Run state ---
        var (isRunning, setIsRunning) = UseState(false);
        var (status, setStatus) = UseState("");
        var (stageStates, setStageStates) = UseState<IReadOnlyDictionary<string, string>>(
            new Dictionary<string, string>());
        var (confirmEstimate, setConfirmEstimate) = UseState<EpisodePreflightResult?>(null);
        var (capText, setCapText) = UseState("");
        var ctsRef = UseRef<CancellationTokenSource?>(null);

        var exportsDir = services.ProjectExportsDir(project.Id);
        var imagesDir = System.IO.Path.Combine(
            AudioNovelify.UI.StoragePaths.ProjectRootDir(services.ProjectsDir, project.Id), "images");
        var safeName = StoragePaths.SanitizeFileName(project.Name, $"project_{project.Id}");
        var outputs = new EpisodeOutputs(
            MixedWav: System.IO.Path.Combine(exportsDir, $"{safeName}_mixed.wav"),
            ImagesDir: imagesDir,
            Mp4: System.IO.Path.Combine(exportsDir, $"{safeName}.mp4"),
            Srt: System.IO.Path.Combine(exportsDir, $"{safeName}.srt"));

        var ledger = new CostLedger(System.IO.Path.Combine(services.DataDir, "cost-ledger.jsonl"));

        Task ShowCostPreviewAsync() => ShowCostPreviewCoreAsync();

        // Fully async: the old path blocked the UI thread on a sync-over-async
        // DB read (all script rows) plus the ledger check for every preview.
        async Task ShowCostPreviewCoreAsync()
        {
            try
            {
                var inputs = await BuildCostInputsAsync(services, project);
                var estimate = EpisodeCostPreflight.Estimate(inputs);
                var preflight = new EpisodeCostPreflight(new CostLedgerAdapter(ledger));
                var result = await preflight.CheckAsync(estimate, DefaultMonthlyCapUsd, CancellationToken.None);
                setCapText($"Monthly cap ${result.MonthlyCapUsd:F2} · spent this month ${result.MonthToDateSpendUsd:F2}");
                setConfirmEstimate(result);
            }
            catch (Exception ex)
            {
                services.LogError($"Episode preflight failed [project={project.Id}]: {ex.Message}");
                setStatus($"Cost preview failed: {ex.Message}");
            }
        }

        // --- Run / cancel ---
        Task StartRunAsync(EpisodeStagePlan plan)
        {
            setIsRunning(true);
            setStatus("Episode running...");
            setStageStates(new Dictionary<string, string>());

            var cts = new CancellationTokenSource();
            ctsRef.Current = cts;

            var runner = BuildRunner(services, project);
            runner.StageEvent += evt =>
            {
                // Events arrive off the UI thread; mutate state through the dispatcher-
                // safe setters the Reactor runtime provides on the composition thread.
                var copy = new Dictionary<string, string>(stageStates);
                copy[PipelineStageNames.ToName(evt.Stage)] = evt.Status switch
                {
                    EpisodeStageStatus.Running => "running",
                    EpisodeStageStatus.Completed => "done",
                    _ => "failed",
                };
                setStageStates(copy);
                if (evt.Status == EpisodeStageStatus.Failed)
                    setStatus($"Stage '{PipelineStageNames.ToName(evt.Stage)}' failed: {evt.Error}");
            };

            _ = Task.Run(async () =>
            {
                try
                {
                    var outcome = await runner.RunAsync(
                        project.Id,
                        new EpisodeRunOptions(plan, MonthlyCapUsd: DefaultMonthlyCapUsd),
                        cts.Token);
                    switch (outcome)
                    {
                        case EpisodeRunOutcome.Completed:
                            setStatus($"Episode complete. Outputs: {outputs.MixedWav}");
                            break;
                        case EpisodeRunOutcome.Cancelled:
                            setStatus("Episode canceled. Re-run to resume from the failed stage.");
                            break;
                        default:
                            setStatus("Episode failed. Re-run to resume from the failed stage.");
                            break;
                    }
                }
                catch (EpisodeCostCapException ex)
                {
                    setStatus(ex.Message);
                }
                catch (OperationCanceledException)
                {
                    setStatus("Episode canceled.");
                }
                catch (Exception ex)
                {
                    services.LogError($"Episode run failed [project={project.Id}]: {ex}");
                    setStatus($"Episode failed: {ex.Message}");
                }
                finally
                {
                    setIsRunning(false);
                    ctsRef.Current = null;
                }
            });

            return Task.CompletedTask;
        }

        void CancelRun() => ctsRef.Current?.Cancel();

        // --- Layout ---

        Element StageRow(string label, string description, bool on, Action<bool> set) =>
            StudioUI.Panel(StudioUI.Columns(12,
                (GridSize.Star(1), VStack(2,
                    StudioUI.CardTitle(label),
                    StudioUI.MutedText(description))),
                (GridSize.Auto, CheckBox(Optional<bool?>.Of(on), v => set(v), label)
                    .VAlign(VerticalAlignment.Center))));

        var stagePlanCard = StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("Stages"),
            StageRow("BGM mix", "Mix voice with BGM/ambience from the mood library ({name}_mixed.wav).", bgmOn, setBgmOn),
            StageRow("Scene images", "Generate per-scene illustrations with the configured image provider.", imagesOn, setImagesOn),
            StageRow("Video (MP4)", "Slideshow MP4 from scene images + narration, with an SRT sidecar.", videoOn, setVideoOn)));

        var stageProgress = StageProgressCard(stageStates);

        var actions = HStack(8,
            isRunning ? ProgressIndeterminate().Width(100) : Empty(),
            Button("Cost preview...", () => _ = ShowCostPreviewAsync()).SecondaryButton().IsEnabled(!isRunning),
            isRunning
                ? Button("Cancel", CancelRun).DangerButton()
                : Button("Start episode", () => StartRunAsync(new EpisodeStagePlan(true, true, bgmOn, imagesOn, videoOn)))
                    .PrimaryButton());

        var outputsCard = OutputsCard(outputs);

        Element? modal = null;
        if (confirmEstimate is { } preflight)
        {
            var est = preflight.Estimate;
            var blocked = preflight.Verdict == EpisodePreflightVerdict.Deny;
            var warn = preflight.Verdict == EpisodePreflightVerdict.Warn;

            var estimateRows = StudioUI.Panel(VStack(8,
                StudioUI.MicroText($"TTS: {est.TtsCharacters:N0} characters"),
                StudioUI.MicroText($"LLM: {est.LlmSections:N0} sections"),
                StudioUI.MicroText($"Images: {est.ImageCount:N0}"),
                StudioUI.Divider(),
                StudioUI.BodyText($"Estimated cost: ${est.EstimatedCostUsd:F2} (estimate, ±20-30%)"),
                StudioUI.MutedText(capText)));

            var warning = warn
                ? StudioUI.StatusBanner(
                    $"Warning: this episode pushes projected spend to ${preflight.Estimate.EstimatedCostUsd + preflight.MonthToDateSpendUsd:F2} " +
                    $"over the monthly cap of ${preflight.MonthlyCapUsd:F2}. You may still proceed.")
                : blocked
                    ? StudioUI.StatusBanner(
                        $"Blocked: the estimate alone (${preflight.Estimate.EstimatedCostUsd:F2}) exceeds the monthly cap " +
                        $"(${preflight.MonthlyCapUsd:F2}). Reduce stages or raise the cap before spending.")
                    : StudioUI.StatusBanner("Within the monthly cap. Ready to spend.");

            var footer = HStack(8,
                    Button("Cancel", () => setConfirmEstimate(null)).SecondaryButton(),
                    blocked
                        ? Empty()
                        : Button("Confirm & spend", () =>
                        {
                            setConfirmEstimate(null);
                            _ = StartRunAsync(new EpisodeStagePlan(true, true, bgmOn, imagesOn, videoOn));
                        }).PrimaryButton())
                .HAlign(HorizontalAlignment.Right);

            modal = StudioUI.ModalOverlay(
                    "Cost preview — one-click episode",
                    "Nothing is spent until you confirm. Estimates use the static price table.",
                    VStack(12, estimateRows, warning),
                    footer,
                    () => setConfirmEstimate(null),
                    canClose: true,
                    maxWidth: 460)
                .WithKey("episode-cost-modal");
        }

        var page = StudioUI.ProjectWorkspacePage(
            projectCtx,
            project,
            "Episode",
            "One button: annotate, render, mix, illustrate, and export the episode — resumable from any failure.",
            actions,
            status,
            VStack(16, stagePlanCard, stageProgress, outputsCard),
            maxWidth: 1000);

        return StudioUI.WithModal(page, modal);
    }

    // ---- Cards -----------------------------------------------------------------

    private static Element StageProgressCard(IReadOnlyDictionary<string, string> states)
    {
        var stages = new[] { "annotate", "tts", "mix", "images", "video" };
        var rows = new List<Element>();
        foreach (var stage in stages)
        {
            var state = states.TryGetValue(stage, out var s) ? s : "pending";
            var (label, tone) = state switch
            {
                "running" => ("running…", BadgeTone.Accent),
                "done" => ("done", BadgeTone.Success),
                "failed" => ("failed", BadgeTone.Danger),
                _ => ("pending", BadgeTone.Neutral),
            };
            rows.Add(StudioUI.Columns(12,
                (GridSize.Star(1), StudioUI.MicroText(stage)),
                (GridSize.Auto, StudioUI.Badge(label, tone))));
        }

        return StudioUI.Panel(VStack(8, new Element[]
        {
            StudioUI.SectionTitle("Progress"),
            VStack(rows.ToArray()),
        }));
    }

    private static Element OutputsCard(EpisodeOutputs outputs)
    {
        Element OutputRow(string label, string path)
        {
            var exists = File.Exists(path);
            var directory = Directory.Exists(path);
            var ready = exists || directory;
            return StudioUI.Columns(12,
                (GridSize.Star(1), VStack(2,
                    StudioUI.CardTitle(label),
                    StudioUI.MicroText(path))),
                (GridSize.Auto, HStack(6,
                    StudioUI.Badge(ready ? "ready" : "not yet", ready ? BadgeTone.Success : BadgeTone.Neutral),
                    Button("Open", () => OpenPath(path))
                        .SecondaryButton()
                        .IsEnabled(ready))));
        }

        return StudioUI.Panel(VStack(8,
            StudioUI.SectionTitle("Outputs"),
            OutputRow("Mixed audio", outputs.MixedWav),
            OutputRow("Scene images", outputs.ImagesDir),
            OutputRow("Video (MP4)", outputs.Mp4),
            OutputRow("Subtitles (SRT)", outputs.Srt)));
    }

    // ---- Helpers ------------------------------------------------------------------

    private static EpisodeCostEstimateInputs BuildCostInputs(AppServices services, ProjectRow project) =>
        // Sync wrapper for the runner's background costInputsResolver (called
        // off the UI thread); the UI path uses BuildCostInputsAsync.
        BuildCostInputsAsync(services, project).GetAwaiter().GetResult();

    /// <summary>
    /// Async cost-input build: the script-row fetch is awaited instead of
    /// blocking the calling (UI) thread.
    /// </summary>
    private static async Task<EpisodeCostEstimateInputs> BuildCostInputsAsync(AppServices services, ProjectRow project)
    {
        // TTS characters: pending chunk texts (done rows cost nothing again).
        var rows = await services.Projects.GetScriptRowsAsync(project.Id);
        var ttsChars = rows.Where(r => r.Status != "done").Sum(r => r.Text?.Length ?? 0);

        // LLM sections: the source text split the same way the annotator splits it.
        var sections = string.IsNullOrWhiteSpace(project.SourceText)
            ? 0
            : AudioNovelify.AnnotationStudio.NovelSectionSplitter.Split(project.SourceText).Count;

        // Images: pending rows get a scene image each (the image stage's cache is
        // content-keyed, so already-generated scenes cost 0 in practice; the estimate
        // is deliberately the upper bound).
        var imageCount = (services.Config.ImageProvider ?? "none").Trim().ToLowerInvariant() is "none" or ""
            ? 0
            : rows.Count(r => r.Status != "done");

        var ttsProvider = (services.Config.TtsProvider ?? "").Trim().ToLowerInvariant();
        var (ledgerProvider, ledgerModel) = ttsProvider switch
        {
            "elevenlabs" => ("elevenlabs", "multilingual"),
            "local" or "sidecar" => ("local", "*"),
            _ => ("openai", services.Config.TtsModel),
        };

        var imageProvider = (services.Config.ImageProvider ?? "none").Trim().ToLowerInvariant();
        var (imgProvider, imgModel) = imageProvider switch
        {
            "gemini" => ("google", AudioNovelify.ImageStudio.GoogleImageProvider.DefaultModel),
            "comfyui" => ("local", "*"),
            _ => ("local", "*"),
        };

        return new EpisodeCostEstimateInputs
        {
            TtsCharacters = ttsChars,
            LlmSections = sections,
            ImageCount = imageCount,
            TtsLedgerProvider = ledgerProvider,
            TtsModel = ledgerModel,
            LlmLedgerProvider = "openai",
            LlmModel = services.Config.LlmModel,
            ImageLedgerProvider = imgProvider,
            ImageModel = imgModel,
        };
    }

    private static EpisodeRunner BuildRunner(AppServices services, ProjectRow project)
    {
        return new EpisodeRunner(
            services.DbFactory,
            services.Projects,
            services.Config,
            services.ProjectsDir,
            project.Name,
            exportsDir: services.ProjectExportsDir(project.Id),
            wavDir: services.ProjectWavDir(project.Id),
            dataDir: services.DataDir,
            llm: services.Llm,
            costInputsResolver: () => BuildCostInputs(services, project),
            ledger: new CostLedgerAdapter(new CostLedger(System.IO.Path.Combine(services.DataDir, "cost-ledger.jsonl"))),
            monthlyCapUsd: DefaultMonthlyCapUsd,
            queue: services.Queue,
            moodLibraryResolver: services.LoadMoodLibrary,
            ffmpeg: services.Ffmpeg,
            ffmpegLocator: services.FfmpegLocator,
            imageProviderResolver: () => new ImageGenerationService(
                    services.DbFactory, services.Config, services.ProjectsDir, services.DataDir)
                .ResolveProvider());
    }

    /// <summary>Opens a file or folder with the OS default handler (best effort).</summary>
    private static void OpenPath(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true,
                });
            else if (OperatingSystem.IsMacOS())
                System.Diagnostics.Process.Start("open", path);
            else
                System.Diagnostics.Process.Start("xdg-open", path);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed to open '{path}': {ex.Message}");
        }
    }
}