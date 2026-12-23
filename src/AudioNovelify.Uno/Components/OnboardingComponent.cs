using AudioNovelify.Gateway;
using AudioNovelify.SoundStage;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

/// <summary>First-run setup checklist over <see cref="OnboardingService"/>.</summary>
public sealed class OnboardingComponent : Component
{
    // Process-wide, so progress survives a trip to Setup or Projects and back.
    private static readonly OnboardingStateMachine Machine = new();
    private static string? _startTag;

    /// <summary>The page to open at launch: this wizard on a first run, else Projects.</summary>
    public static string StartTag(AppServices services) => _startTag ??=
        !File.Exists(MarkerPath(services)) && CreateService(services).IsFirstRun() ? "welcome" : "projects";

    private static string MarkerPath(AppServices services) => Path.Combine(services.DataDir, "onboarding-done");

    private static OnboardingService CreateService(AppServices services)
    {
        var config = services.Config;
        var llmSettings = new LlmProviderSettings(
            LlmProviderSettings.ParseProvider(config.LlmProvider),
            config.LlmBaseUrl, config.LlmApiKey, config.LlmModel, config.LlmCliPath);
        return new OnboardingService(
            Path.Combine(services.DataDir, "config.json"),
            services.DataDir,
            new LlmHealthProbe(services.Http, services.Llm, llmSettings),
            new TtsConnectionProbe(services.Tts),
            // Off the UI context: StartTag blocks on this during the first render.
            projectCounter: () => Task.Run(() => services.Projects.ListSummariesAsync()).GetAwaiter().GetResult().Count);
    }

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        var (state, setState) = UseState(Machine.Snapshot());
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);

        // A project made through the create dialog completes step 4.
        var hasProject = projectCtx.Projects.Count > 0;
        var current = NextStep(state, hasProject);

        Task RunAsync(string busy, Func<OnboardingService, Task<OnboardingStepOutcome>> step) =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, busy, async () =>
            {
                var service = CreateService(services);
                var outcome = await step(service);
                setState(Machine.Advance(outcome.Step, outcome.Status, outcome.Hint));
                if (outcome.Step == OnboardingStep.InitSampleLibrary)
                    await service.BuildAndWriteReportAsync();
                setStatus(outcome.Status == OnboardingStepStatus.Completed
                    ? "Done."
                    : outcome.Hint ?? "Not ready yet. You can continue and fix it later in Setup.");
            }, "Step failed");

        Task TestLlmAsync() => RunAsync("Testing the LLM connection...", s => s.RunConfigureLlmStepAsync());

        Task TestTtsAsync() => RunAsync("Testing the TTS connection...", s => s.RunConfigureTtsStepAsync());

        Task InitLibraryAsync() => RunAsync("Generating the sample library...", s => s.RunSampleLibraryStepAsync(
            () => Task.Run(() =>
            {
                // Never overwrite a library the user already has.
                if (!File.Exists(Path.Combine(services.BgmLibraryDir, SeedLibrary.ManifestFileName)))
                    SeedLibrary.Generate(services.BgmLibraryDir);
            })));

        void Skip(OnboardingStep step)
        {
            setState(Machine.Skip(step));
            setStatus("");
        }

        void Finish()
        {
            try
            {
                File.WriteAllText(MarkerPath(services), DateTimeOffset.UtcNow.ToString("O"));
            }
            catch (Exception ex)
            {
                services.LogError($"Could not save the onboarding marker: {ex.Message}");
            }
            projectCtx.NavigateTo("projects");
        }

        ButtonElement BusyButton(string label, Action onClick) => Button(label, onClick).IsEnabled(!isBusy);

        Element StepActions(OnboardingStep step) => step switch
        {
            OnboardingStep.ConfigureLlm => HStack(8,
                BusyButton("Test LLM connection", () => _ = TestLlmAsync()).PrimaryButton(),
                BusyButton("Open Setup", () => projectCtx.NavigateTo("setup")).SecondaryButton(),
                BusyButton("Skip", () => Skip(step)).GhostButton()),
            OnboardingStep.ConfigureTts => HStack(8,
                BusyButton("Test TTS connection", () => _ = TestTtsAsync()).PrimaryButton(),
                BusyButton("Open Setup", () => projectCtx.NavigateTo("setup")).SecondaryButton(),
                BusyButton("Skip", () => Skip(step)).GhostButton()),
            OnboardingStep.InitSampleLibrary => HStack(8,
                BusyButton("Generate sample library", () => _ = InitLibraryAsync()).PrimaryButton(),
                BusyButton("Skip", () => Skip(step)).GhostButton()),
            OnboardingStep.CreateFirstProject => HStack(8,
                BusyButton("Create a project", projectCtx.OpenCreateProject).PrimaryButton(),
                BusyButton("Skip", () => Skip(step)).GhostButton()),
            _ => Empty(),
        };

        var rows = OnboardingChecklist.Build(state)
            .Select(row =>
            {
                var done = row.Step == OnboardingStep.CreateFirstProject && hasProject;
                var rowStatus = done ? OnboardingStepStatus.Completed : row.Status;
                var needsAttention = rowStatus is OnboardingStepStatus.Degraded or OnboardingStepStatus.Failed;
                var isCurrent = row.Step == current;
                var (label, tone) = rowStatus switch
                {
                    OnboardingStepStatus.Completed => ("Done", BadgeTone.Success),
                    OnboardingStepStatus.Skipped => ("Skipped", BadgeTone.Neutral),
                    _ when needsAttention => ("Needs attention", BadgeTone.Warning),
                    _ when isCurrent => ("Current", BadgeTone.Accent),
                    _ => ("Not started", BadgeTone.Neutral),
                };
                var title = row.Step switch
                {
                    OnboardingStep.ConfigureLlm => "1. Connect an LLM",
                    OnboardingStep.ConfigureTts => "2. Connect text-to-speech",
                    OnboardingStep.InitSampleLibrary => "3. Sample music library (optional)",
                    _ => "4. Create your first project",
                };
                return (Element)StudioUI.ListRow(VStack(8,
                        StudioUI.Columns(12,
                            (GridSize.Star(1), StudioUI.CardTitle(title).VAlign(VerticalAlignment.Center)),
                            (GridSize.Auto, StudioUI.Badge(label, tone))),
                        done ? Empty() : StudioUI.MutedText(row.Hint ?? ""),
                        isCurrent || needsAttention ? StepActions(row.Step) : Empty()),
                        highlighted: isCurrent)
                    .WithKey($"step-{row.Step}");
            })
            .ToList();

        if (current == OnboardingStep.Done)
            rows.Add(StudioUI.EmptyState("You're set", ChecklistSnapshot.DefaultHint(OnboardingStep.Done)));

        return StudioUI.WorkspacePage(
            "Getting started",
            "Four steps to your first audiobook. Nothing here is required.",
            HStack(8,
                isBusy ? ProgressIndeterminate().Width(100) : Empty(),
                current == OnboardingStep.Done
                    ? Button("Finish", Finish).PrimaryButton()
                    : Button("Don't show at startup", Finish).SecondaryButton()),
            status,
            VStack(12, rows.ToArray()),
            maxWidth: 760);
    }

    // The machine's CurrentStep follows the last recorded outcome, which jumps
    // backwards when an earlier step is re-tested. Show the first open step instead.
    private static OnboardingStep NextStep(OnboardingStateSnapshot state, bool hasProject) =>
        Enum.GetValues<OnboardingStep>()
            .Where(s => s != OnboardingStep.Done && !(s == OnboardingStep.CreateFirstProject && hasProject))
            .Where(s => state.OutcomeFor(s) is null)
            .DefaultIfEmpty(OnboardingStep.Done)
            .First();
}
