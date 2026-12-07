using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class SetupComponent : Component
{
    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var (llmBaseUrl, setLlmBaseUrl) = UseState(services.Config.LlmBaseUrl);
        var (llmApiKey, setLlmApiKey) = UseState(services.Config.LlmApiKey);
        var (llmModel, setLlmModel) = UseState(services.Config.LlmModel);
        var (voice, setVoice) = UseState(services.Config.Voice);
        var (annotatePromptPath, setAnnotatePromptPath) = UseState(services.Config.AnnotatePromptPath);
        var (reviewPromptPath, setReviewPromptPath) = UseState(services.Config.ReviewPromptPath);
        var (sidecarScriptPath, setSidecarScriptPath) = UseState(services.Config.SidecarScriptPath);
        var (status, setStatus) = UseState("");
        var (sidecarStatus, setSidecarStatus) = UseState(services.Host.SidecarStatus);

        UseEffect(() =>
        {
            void OnStatusChanged(string s) => setSidecarStatus(s);
            services.Host.SidecarStatusChanged += OnStatusChanged;
            setSidecarStatus(services.Host.SidecarStatus);
            return () => services.Host.SidecarStatusChanged -= OnStatusChanged;
        }, []);

        async Task SaveAsync()
        {
            try
            {
                services.Config.LlmBaseUrl = llmBaseUrl;
                services.Config.LlmApiKey = llmApiKey;
                services.Config.LlmModel = llmModel;
                services.Config.Voice = voice;
                services.Config.AnnotatePromptPath = annotatePromptPath;
                services.Config.ReviewPromptPath = reviewPromptPath;
                services.Config.SidecarScriptPath = sidecarScriptPath;
                await services.Config.SaveAsync();
                setStatus("Saved.");
            }
            catch (Exception ex)
            {
                setStatus($"Save failed: {ex.Message}");
            }
        }

        return ReactorHelpers.PageScroll("Setup",
            Material3.BodySecondary(sidecarStatus),
            TextBox(llmBaseUrl, setLlmBaseUrl, placeholderText: "http://localhost:1234/v1", header: "LLM Base URL"),
            PasswordBox(llmApiKey, setLlmApiKey, placeholderText: "API key").Header("LLM API Key"),
            TextBox(llmModel, setLlmModel, placeholderText: "qwen", header: "LLM Model"),
            TextBox(voice, setVoice, placeholderText: "Ryan", header: "TTS Voice"),
            HStack(8,
                TextBox(annotatePromptPath, setAnnotatePromptPath, placeholderText: "(default)", header: "Annotate prompt file").Flex(1),
                ReactorHelpers.BrowseFileButton("Browse...", setAnnotatePromptPath).VAlign(VerticalAlignment.Bottom)
            ),
            HStack(8,
                TextBox(reviewPromptPath, setReviewPromptPath, placeholderText: "(default)", header: "Review prompt file").Flex(1),
                ReactorHelpers.BrowseFileButton("Browse...", setReviewPromptPath).VAlign(VerticalAlignment.Bottom)
            ),
            HStack(8,
                TextBox(sidecarScriptPath, setSidecarScriptPath, placeholderText: "(auto-detected engine/shim.py)", header: "Sidecar script path").Flex(1),
                ReactorHelpers.BrowseFileButton("Browse...", setSidecarScriptPath).VAlign(VerticalAlignment.Bottom)
            ),
            Button("Save Configuration", () => _ = SaveAsync()).MaterialFilled(),
            Material3.BodySecondary(status)
        );
    }
}
