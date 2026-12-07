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

        return ReactorHelpers.PageScroll("Dataset Builder",
            HStack(12,
                TextBox(projectName, setProjectName, placeholderText: "project name", header: "Project Name").Width(220),
                TextBox(voiceDescription, setVoiceDescription, placeholderText: "voice description", header: "Voice Description").Flex(1)
            ),
            HStack(12,
                Button("Create", CreateProject).MaterialFilled().IsEnabled(!isBusy),
                Button("Load", LoadProject).MaterialTonal().IsEnabled(!isBusy),
                Button("Preview All", () => _ = PreviewAllAsync()).MaterialOutlined().IsEnabled(!isBusy),
                isBusy ? ProgressIndeterminate().Width(120) : Empty()
            ),
            HStack(12,
                TextBox(sampleText, setSampleText, placeholderText: "sample text", header: "Sample Text").Flex(1),
                ComboBox(Emotions, emotionIdx, setEmotionIdx).Width(160),
                Button("Add Sample", AddSample).MaterialTonal().VAlign(VerticalAlignment.Bottom).IsEnabled(!isBusy)
            ),
            Material3.BodySecondary(status),
            VStack(8,
                ForEach(samples, (s, idx) =>
                    Material3.Card(HStack(12,
                        Material3.TitleSmall(s.Emotion).Width(100),
                        Material3.Body(s.Text).Flex(1),
                        Material3.Label(s.AudioFile is null ? "(no audio)" : "(audio ok)")
                    )).Padding(12).WithKey($"ds-{idx}")
                )
            )
        );
    }
}
