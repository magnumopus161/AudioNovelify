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

    /// <summary>
    /// Validates a dataset project name at the UI boundary before it reaches the
    /// filesystem: no path separators, no invalid filename characters, no reserved
    /// names. Returns false when the name is unusable (caller shows the error).
    /// </summary>
    internal static bool IsSafeProjectName(string name, out string reason)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            reason = "Project name cannot be empty.";
            return false;
        }

        if (name.IndexOfAny(new[] { '/', '\\' }) >= 0)
        {
            reason = "Project name cannot contain path separators.";
            return false;
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            reason = "Project name contains characters not allowed in file names.";
            return false;
        }

        if (name is "." or "..")
        {
            reason = "Project name is not a valid directory name.";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>True when a sample's audio file actually has content.</summary>
    internal static bool HasAudio(DatasetSample sample, string? audioFile, Func<string, long?> lengthOf) =>
        !string.IsNullOrEmpty(sample.AudioFile) && (lengthOf(audioFile ?? sample.AudioFile ?? "") ?? 0) > 0;

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var (projectName, setProjectName) = UseState("");
        var (activeProjectName, setActiveProjectName) = UseState<string?>(null);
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

            var name = projectName.Trim();
            if (!IsSafeProjectName(name, out var nameError))
            {
                setStatus(nameError);
                return;
            }

            try
            {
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

            var name = projectName.Trim();
            if (!IsSafeProjectName(name, out var nameError))
            {
                setStatus(nameError);
                return;
            }

            try
            {
                var project = store.Load(name);
                setActiveProjectName(name);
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

            var name = projectName.Trim();
            if (!IsSafeProjectName(name, out var nameError))
            {
                setStatus(nameError);
                return;
            }

            try
            {
                var emotion = emotionIdx >= 0 && emotionIdx < Emotions.Length ? Emotions[emotionIdx] : "neutral";
                store.AddSample(name, sampleText.Trim(), emotion);
                setActiveProjectName(name);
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

            var name = projectName.Trim();
            if (!IsSafeProjectName(name, out var nameError))
            {
                setStatus(nameError);
                return Task.CompletedTask;
            }

            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Generating dataset previews...", async () =>
            {
                var project = store.Load(name);
                setActiveProjectName(name);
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
                    {
                        var audioPath = s.AudioFile is not null && activeProjectName is string loadedName
                            ? store.SamplePath(loadedName, idx)
                            : null;
                        var audioReady = audioPath is not null
                            && File.Exists(audioPath)
                            && new FileInfo(audioPath).Length > 0;
                        var audioLabel = audioReady
                            ? "Audio ready"
                            : s.AudioFile is null
                                ? "No audio"
                                : "Empty audio";
                        var audioTone = audioReady
                            ? BadgeTone.Success
                            : s.AudioFile is null
                                ? BadgeTone.Neutral
                                : BadgeTone.Warning;
                        return StudioUI.ListRow(StudioUI.Columns(10,
                            (GridSize.Auto, StudioUI.Badge(s.Emotion, BadgeTone.Accent)),
                            (GridSize.Star(1), StudioUI.BodyText(s.Text).VAlign(VerticalAlignment.Center)),
                            (GridSize.Auto, StudioUI.Badge(audioLabel, audioTone))))
                            .WithKey($"ds-{idx}");
                    })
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
