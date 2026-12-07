using AudioNovelify.Core;
using AudioNovelify.Gateway;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class DatasetComponent : Component
{
    private static readonly string[] Emotions = Emotion.All.ToArray();

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var (projectName, setProjectName) = UseState("");
        var (voiceDescription, setVoiceDescription) = UseState("");
        var (sampleText, setSampleText) = UseState("");
        var (emotionIdx, setEmotionIdx) = UseState(0);
        var (samples, setSamples) = UseState(new List<DatasetSample>());
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);

        var store = new DatasetProjectStore(services.DatasetsDir);

        void RefreshSamples(string name)
        {
            try
            {
                setSamples(store.Load(name).Rows.ToList());
            }
            catch
            {
                setSamples(new List<DatasetSample>());
            }
        }

        void CreateProject()
        {
            if (string.IsNullOrWhiteSpace(projectName))
            {
                setStatus("Enter a project name.");
                return;
            }

            try
            {
                var name = projectName.Trim();
                store.Create(name, voiceDescription.Trim());
                setStatus($"Created {name}.");
                RefreshSamples(name);
            }
            catch (Exception ex)
            {
                setStatus($"Create failed: {ex.Message}");
            }
        }

        void LoadProject()
        {
            if (string.IsNullOrWhiteSpace(projectName))
            {
                setStatus("Enter a project name.");
                return;
            }

            try
            {
                var project = store.Load(projectName.Trim());
                setVoiceDescription(project.Description);
                setSamples(project.Rows.ToList());
                setStatus($"Loaded {project.Rows.Count} samples.");
            }
            catch (Exception ex)
            {
                setStatus($"Load failed: {ex.Message}");
            }
        }

        void AddSample()
        {
            if (string.IsNullOrWhiteSpace(projectName) || string.IsNullOrWhiteSpace(sampleText))
            {
                setStatus("Provide both a project name and sample text.");
                return;
            }

            try
            {
                var name = projectName.Trim();
                var emotion = emotionIdx >= 0 && emotionIdx < Emotions.Length ? Emotions[emotionIdx] : "neutral";
                store.AddSample(name, sampleText.Trim(), emotion);
                var updated = store.Load(name).Rows.ToList();
                setSamples(updated);
                setStatus($"Added sample ({updated.Count} total).");
            }
            catch (Exception ex)
            {
                setStatus($"Add sample failed: {ex.Message}");
            }
        }

        Task PreviewAllAsync()
        {
            if (string.IsNullOrWhiteSpace(projectName))
            {
                setStatus("Enter a project name.");
                return Task.CompletedTask;
            }

            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Generating dataset previews...", async () =>
            {
                var name = projectName.Trim();
                var project = store.Load(name);
                for (var i = 0; i < project.Rows.Count; i++)
                {
                    var wav = await services.Tts.VoiceDesignAsync(project.Description, project.Rows[i].Text);
                    store.SaveAudio(name, i, wav);
                }
                RefreshSamples(name);
                setStatus("Previews ready.");
            }, "Preview failed");
        }

        var actions = HStack(8,
            isBusy ? ProgressIndeterminate().Width(100) : Empty(),
            Button("Load", LoadProject).SecondaryButton().IsEnabled(!isBusy),
            Button("Preview All", () => _ = PreviewAllAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Create", CreateProject).PrimaryButton().IsEnabled(!isBusy));

        var projectPanel = StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("Dataset Project"),
            TextBox(projectName, setProjectName, placeholderText: "project name", header: "Project Name").StudioInput(),
            TextBox(voiceDescription, setVoiceDescription, placeholderText: "voice description", header: "Voice Description").StudioInput()
        ));

        var addSamplePanel = StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("Add Dataset Sample"),
            TextBox(sampleText, setSampleText, placeholderText: "sample text", header: "Sample Text").StudioInput(),
            VStack(6,
                StudioUI.FieldLabel("Emotion"),
                ComboBox(Emotions, emotionIdx, setEmotionIdx).StudioInput().HAlign(HorizontalAlignment.Stretch)),
            Button("Add Sample", AddSample).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy)
        ));

        var rightColumn = StudioUI.Panel(VStack(12,
            StudioUI.Columns(8,
                (GridSize.Star(1), StudioUI.SectionTitle("Dataset Samples")),
                (GridSize.Auto, StudioUI.Badge($"{samples.Count} samples", samples.Count > 0 ? BadgeTone.Accent : BadgeTone.Neutral))),
            samples.Count == 0
                ? StudioUI.EmptyState("No samples yet", "Create or load a dataset project on the left, then add emotion samples.")
                : VStack(8,
                    ForEach(samples, (s, idx) =>
                        StudioUI.ListRow(StudioUI.Columns(10,
                            (GridSize.Auto, StudioUI.Badge(s.Emotion, BadgeTone.Accent)),
                            (GridSize.Star(1), StudioUI.BodyText(s.Text).VAlign(VerticalAlignment.Center)),
                            (GridSize.Auto, StudioUI.Badge(
                                s.AudioFile is null ? "No audio" : "Audio ready",
                                s.AudioFile is null ? BadgeTone.Neutral : BadgeTone.Success))))
                            .WithKey($"ds-{idx}")
                    )
                )
        ));

        return StudioUI.WorkspacePage(
            "Dataset Builder",
            "Curate multi-emotion speech datasets and preview audio samples.",
            actions,
            status,
            StudioUI.Columns(20,
                (GridSize.Star(0.95), VStack(16, projectPanel, addSamplePanel).VAlign(VerticalAlignment.Top)),
                (GridSize.Star(1.25), rightColumn.VAlign(VerticalAlignment.Top))));
    }
}
