using AudioNovelify.UI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;
using WinUI = Microsoft.UI.Xaml.Controls;

namespace AudioNovelify.Uno.Components;

public sealed class DesignerComponent : Component
{
    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var (voiceName, setVoiceName) = UseState("custom_voice");
        var (description, setDescription) = UseState("");
        var (sampleText, setSampleText) = UseState("Hello world.");
        var (lastOutputPath, setLastOutputPath) = UseState("");
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);

        Task DesignAsync()
        {
            if (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(sampleText))
            {
                setStatus("Provide both a voice description and sample text.");
                return Task.CompletedTask;
            }

            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Designing voice...", async () =>
            {
                var wav = await services.Tts.VoiceDesignAsync(description.Trim(), sampleText.Trim());
                Directory.CreateDirectory(services.DesignedVoicesDir);
                var safeName = StoragePaths.SanitizeFileName(voiceName, "custom_voice");
                var path = Path.Combine(services.DesignedVoicesDir, $"{safeName}.wav");
                await File.WriteAllBytesAsync(path, wav);
                setLastOutputPath(path);
                setStatus($"Saved {path}.");
            }, "Voice design failed");
        }

        return ReactorHelpers.PageScroll("Voice Designer",
            TextBox(voiceName, setVoiceName, placeholderText: "custom_voice", header: "Voice Name"),
            TextBox(description, setDescription,
                    placeholderText: "Warm baritone narrator with steady pacing",
                    header: "Voice Description")
                .OnMount(el =>
                {
                    var tb = (WinUI.TextBox)el;
                    tb.AcceptsReturn = true;
                    tb.TextWrapping = TextWrapping.Wrap;
                    tb.MinHeight = 90;
                }),
            TextBox(sampleText, setSampleText, header: "Sample Text")
                .OnMount(el =>
                {
                    var tb = (WinUI.TextBox)el;
                    tb.AcceptsReturn = true;
                    tb.TextWrapping = TextWrapping.Wrap;
                    tb.MinHeight = 90;
                }),
            HStack(12,
                Button("Generate Voice Reference", () => _ = DesignAsync()).MaterialFilled().IsEnabled(!isBusy),
                isBusy ? ProgressIndeterminate().Width(120) : Empty()
            ),
            Material3.Label(lastOutputPath),
            Material3.BodySecondary(status)
        );
    }
}
