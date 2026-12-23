using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;
using WinUI = Microsoft.UI.Xaml.Controls;

namespace AudioNovelify.Uno.Components;

public sealed class DesignerComponent : Component
{
    private static List<string> ListProjectWavs(string voicesDir)
    {
        if (!Directory.Exists(voicesDir))
            return new List<string>();
        return Directory.EnumerateFiles(voicesDir, "*.wav")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Voice Designer", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        var voicesDir = services.ProjectVoicesDir(project.Id);
        var (voiceName, setVoiceName) = UseState("custom_voice");
        var (description, setDescription) = UseState("");
        var (sampleText, setSampleText) = UseState("Hello world.");
        var (characters, setCharacters) = UseState(new List<CharacterRow>());
        var (assignIdx, setAssignIdx) = UseState(0);
        var (existingWavs, setExistingWavs) = UseState(new List<string>());
        var (lastOutputPath, setLastOutputPath) = UseState("");
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);

        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadAsync()
            {
                try
                {
                    services.EnsureProjectDirs(project.Id);
                    var loadedChars = await services.Projects.GetCharactersAsync(project.Id);
                    var wavs = ListProjectWavs(voicesDir);
                    if (!disposed)
                    {
                        setCharacters(loadedChars.ToList());
                        setExistingWavs(wavs);
                    }
                }
                catch (Exception ex)
                {
                    if (!disposed)
                        setStatus($"Failed to load voices: {ex.Message}");
                }
            }
            _ = LoadAsync();
            return () => disposed = true;
        }, [project.Id]);

        Task DesignAsync()
        {
            if (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(sampleText))
            {
                setStatus("Provide both a voice description and sample text.");
                return Task.CompletedTask;
            }

            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Designing voice...", async () =>
            {
                var trimmedDesc = description.Trim();
                var trimmedSample = sampleText.Trim();
                var wav = await services.Tts.VoiceDesignAsync(trimmedDesc, trimmedSample);

                services.EnsureProjectDirs(project.Id);
                var safeName = StoragePaths.SanitizeFileName(voiceName, "custom_voice");
                var path = Path.Combine(voicesDir, $"{safeName}.wav");
                await File.WriteAllBytesAsync(path, wav);
                await File.WriteAllTextAsync(Path.ChangeExtension(path, ".txt"), trimmedSample);

                string assignedMsg = "";
                if (assignIdx > 0 && assignIdx <= characters.Count)
                {
                    var target = characters[assignIdx - 1];
                    await services.Projects.UpsertCharacterAsync(
                        project.Id,
                        target.Name,
                        target.Voice,
                        target.AliasOf,
                        trimmedDesc,
                        trimmedSample,
                        path,
                        target.Notes);
                    var reloadedChars = await services.Projects.GetCharactersAsync(project.Id);
                    setCharacters(reloadedChars.ToList());
                    projectCtx.RefreshProjects();
                    assignedMsg = $" and assigned to {target.Name}";
                }

                setExistingWavs(ListProjectWavs(voicesDir));
                setLastOutputPath(path);
                setStatus($"Saved {Path.GetFileName(path)}{assignedMsg}.");
            }, "Voice design failed");
        }

        var assignOptions = new[] { "(Don't assign)" }
            .Concat(characters.Select(c => c.Name))
            .ToArray();

        var canDesign = TtsCapabilities.UsesReferenceAudio(services.Config.TtsProvider, services.Config.TtsModel);
        var actions = HStack(8,
            canDesign ? Empty() : StudioUI.MutedText("The current TTS model cannot design or clone voices."),
            isBusy ? ProgressIndeterminate().Width(100) : Empty(),
            Button("Generate Voice Reference", () => _ = DesignAsync()).PrimaryButton().IsEnabled(!isBusy && canDesign));

        var leftFormPanel = StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("Design Reference Voice"),
            StudioUI.Columns(12,
                (GridSize.Star(1), TextBox(voiceName, setVoiceName, placeholderText: "custom_voice", header: "Voice Name").StudioInput()),
                (GridSize.Px(220), VStack(6,
                    StudioUI.FieldLabel("Assign to Character"),
                    ComboBox(assignOptions, assignIdx, setAssignIdx).StudioInput().HAlign(HorizontalAlignment.Stretch)))),
            TextBox(description, setDescription,
                    placeholderText: "Warm baritone narrator with steady pacing",
                    header: "Voice Description")
                .StudioInput()
                .OnMount(el =>
                {
                    var tb = (WinUI.TextBox)el;
                    tb.AcceptsReturn = true;
                    tb.TextWrapping = TextWrapping.Wrap;
                    tb.MinHeight = 110;
                }),
            TextBox(sampleText, setSampleText, header: "Sample Text")
                .StudioInput()
                .OnMount(el =>
                {
                    var tb = (WinUI.TextBox)el;
                    tb.AcceptsReturn = true;
                    tb.TextWrapping = TextWrapping.Wrap;
                    tb.MinHeight = 110;
                }),
            string.IsNullOrWhiteSpace(lastOutputPath) ? Empty() : StudioUI.MicroText($"Latest file: {lastOutputPath}")
        ));

        var rightFilesPanel = StudioUI.Panel(VStack(12,
            StudioUI.Columns(8,
                (GridSize.Star(1), StudioUI.SectionTitle("Project Voice Files")),
                (GridSize.Auto, StudioUI.Badge($"{existingWavs.Count} files", existingWavs.Count > 0 ? BadgeTone.Accent : BadgeTone.Neutral))),
            existingWavs.Count == 0
                ? StudioUI.EmptyState("No designed voices yet", "Generate a reference clip on the left to save WAV files in this project.")
                : VStack(8,
                    ForEach(existingWavs, p =>
                        StudioUI.ListRow(StudioUI.Columns(10,
                            (GridSize.Auto, StudioUI.CardTitle(Path.GetFileName(p)).VAlign(VerticalAlignment.Center)),
                            (GridSize.Star(1), StudioUI.MicroText(p).VAlign(VerticalAlignment.Center)))).WithKey($"wav-{p}")
                    )
                )
        ));

        return StudioUI.ProjectWorkspacePage(
            projectCtx,
            project,
            "Voice Designer",
            "Synthesize custom reference voice clips and optionally bind them to a character.",
            actions,
            status,
            StudioUI.Columns(20,
                (GridSize.Star(1.25), leftFormPanel.VAlign(VerticalAlignment.Top)),
                (GridSize.Star(0.9), rightFilesPanel.VAlign(VerticalAlignment.Top))));
    }
}
