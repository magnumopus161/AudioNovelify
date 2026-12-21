using AudioNovelify.Gateway;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class SetupComponent : Component
{
    private static readonly string[] TtsProviderLabels =
    [
        "OpenAI-compatible (/audio/speech)",
        "ElevenLabs",
    ];

    private static readonly string[] ImageProviderLabels =
    [
        "None (skip image stage)",
        "Google Gemini",
        "ComfyUI (local)",
    ];

    private static readonly LlmProviderKind[] LlmProviderKinds =
    [
        LlmProviderKind.OpenAiCompatible,
        LlmProviderKind.CodexCli,
        LlmProviderKind.OpenCodeCli,
        LlmProviderKind.AntigravityCli,
    ];

    private static readonly string[] LlmProviderLabels =
        LlmProviderKinds.Select(LlmProviderSettings.DisplayName).ToArray();

    private static string GetLoginButtonLabel(LlmProviderKind kind) => kind switch
    {
        LlmProviderKind.CodexCli => "Login with Codex",
        LlmProviderKind.OpenCodeCli => "Login with OpenCode",
        LlmProviderKind.AntigravityCli => "Login with Antigravity",
        _ => "Login",
    };

    private static string GetInstallButtonLabel(LlmProviderKind kind) => kind switch
    {
        LlmProviderKind.CodexCli => "Install Codex CLI",
        LlmProviderKind.OpenCodeCli => "Install OpenCode CLI",
        LlmProviderKind.AntigravityCli => "Install Antigravity CLI",
        _ => "Install CLI",
    };

    private static BadgeTone GetLlmBadgeTone(LlmAuthStatus? auth)
    {
        if (auth is null)
            return BadgeTone.Warning;
        if (auth.IsAuthenticated)
            return BadgeTone.Success;
        return auth.CliFound ? BadgeTone.Warning : BadgeTone.Danger;
    }

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var (ttsProvider, setTtsProvider) = UseState(services.Config.TtsProvider);
        var (ttsBaseUrl, setTtsBaseUrl) = UseState(services.Config.TtsBaseUrl);
        var (ttsApiKey, setTtsApiKey) = UseState(services.Config.TtsApiKey);
        var (ttsModel, setTtsModel) = UseState(services.Config.TtsModel);
        var (voice, setVoice) = UseState(services.Config.Voice);

        var (llmProvider, setLlmProvider) = UseState(
            LlmProviderSettings.ToConfigKey(LlmProviderSettings.ParseProvider(services.Config.LlmProvider)));
        var (llmBaseUrl, setLlmBaseUrl) = UseState(services.Config.LlmBaseUrl);
        var (llmApiKey, setLlmApiKey) = UseState(services.Config.LlmApiKey);
        var (llmModel, setLlmModel) = UseState(services.Config.LlmModel);
        var (llmCliPath, setLlmCliPath) = UseState(services.Config.LlmCliPath);
        var (annotatePromptPath, setAnnotatePromptPath) = UseState(services.Config.AnnotatePromptPath);
        var (reviewPromptPath, setReviewPromptPath) = UseState(services.Config.ReviewPromptPath);
        var (sidecarUrl, setSidecarUrl) = UseState(services.Config.SidecarUrl);
        var (bgmLibraryDir, setBgmLibraryDir) = UseState(services.Config.BgmLibraryDir);
        var (sceneImagesDir, setSceneImagesDir) = UseState(services.Config.SceneImagesDir);
        var (ffmpegPath, setFfmpegPath) = UseState(services.Config.FfmpegPath);

        var (imageProvider, setImageProvider) = UseState(services.Config.ImageProvider);
        var (imageGoogleApiKey, setImageGoogleApiKey) = UseState(services.Config.ImageGoogleApiKey);
        var (imageComfyUiUrl, setImageComfyUiUrl) = UseState(services.Config.ImageComfyUiUrl);
        var (imageComfyUiCheckpoint, setImageComfyUiCheckpoint) = UseState(services.Config.ImageComfyUiCheckpoint);
        var (imageOutputDir, setImageOutputDir) = UseState(services.Config.ImageOutputDir);

        var (status, setStatus) = UseState("");
        var (isTesting, setIsTesting) = UseState(false);
        var (isAuthBusy, setIsAuthBusy) = UseState(false);
        var (ttsStatus, setTtsStatus) = UseState(services.Host.TtsStatus);
        var (llmAuth, setLlmAuth) = UseState<LlmAuthStatus?>(null);

        var (ttsModels, setTtsModels) = UseState(Array.Empty<string>());
        var (ttsModelsBusy, setTtsModelsBusy) = UseState(false);
        var (ttsModelsHint, setTtsModelsHint) = UseState("");
        var (ttsCustomModelMode, setTtsCustomModelMode) = UseState(false);

        var (llmModels, setLlmModels) = UseState(Array.Empty<string>());
        var (llmModelsBusy, setLlmModelsBusy) = UseState(false);
        var (llmModelsHint, setLlmModelsHint) = UseState("");
        var (llmCustomModelMode, setLlmCustomModelMode) = UseState(false);

        // Mutable counters/flags held in refs (not state) so async callbacks can
        // read and write them without triggering re-renders. Refs are shared
        // across renders, which is what makes them safe for in-flight callbacks.
        var ttsModelReqId = UseRef(0);
        var llmModelReqId = UseRef(0);
        var disposedRef = UseRef(true);

        static int IncrementReq(Ref<int> r)
        {
            var next = r.Current + 1;
            r.Current = next;
            return next;
        }

        static bool IsDisposed(Ref<bool> r) => r.Current;

        static string NormalizeImageProvider(string provider)
        {
            var p = (provider ?? "").Trim().ToLowerInvariant();
            return p switch
            {
                "gemini" or "google" => "gemini",
                "comfyui" or "comfy" => "comfyui",
                _ => "none",
            };
        }

        TtsProviderSettings BuildCurrentTtsSettings(
            string? providerOverride = null,
            string? baseUrlOverride = null,
            string? apiKeyOverride = null,
            string? modelOverride = null,
            string? voiceOverride = null) =>
            new(
                TtsProviderSettings.ParseProvider(providerOverride ?? ttsProvider),
                baseUrlOverride ?? ttsBaseUrl,
                apiKeyOverride ?? ttsApiKey,
                modelOverride ?? ttsModel,
                voiceOverride ?? voice);

        LlmProviderSettings BuildCurrentLlmSettings(
            string? providerOverride = null,
            string? baseUrlOverride = null,
            string? apiKeyOverride = null,
            string? cliPathOverride = null,
            string? modelOverride = null) =>
            new(
                LlmProviderSettings.ParseProvider(providerOverride ?? llmProvider),
                baseUrlOverride ?? llmBaseUrl,
                apiKeyOverride ?? llmApiKey,
                modelOverride ?? llmModel,
                cliPathOverride ?? llmCliPath);

        async Task RefreshTtsModelsAsync(TtsProviderSettings settings, bool updateBanner = false)
        {
            var reqId = IncrementReq(ttsModelReqId);
            setTtsModelsBusy(true);
            setTtsModelsHint("Detecting TTS models...");
            if (updateBanner)
                setStatus("Detecting TTS models...");

            try
            {
                var probe = new TtsGateway(services.Http, () => settings);
                var result = await probe.ListModelsAsync(settings);
                if (disposedRef.Current || reqId != ttsModelReqId.Current)
                    return;

                var models = result.Models.ToArray();
                setTtsModels(models);

                if (models.Length > 0)
                {
                    if (string.IsNullOrWhiteSpace(settings.Model))
                        setTtsModel(models[0]);
                    setTtsModelsHint($"{models.Length} model(s) detected.");
                    if (updateBanner)
                        setStatus($"Detected {models.Length} TTS model(s).");
                }
                else
                {
                    var hint = string.IsNullOrWhiteSpace(result.Error)
                        ? "No TTS models detected; enter model manually."
                        : $"Auto-detect unavailable: {result.Error}";
                    setTtsModelsHint(hint);
                    if (updateBanner)
                        setStatus(hint);
                }
            }
            catch (Exception ex)
            {
                if (disposedRef.Current || reqId != ttsModelReqId.Current)
                    return;

                var hint = $"Auto-detect failed: {ex.Message}";
                setTtsModels([]);
                setTtsModelsHint(hint);
                if (updateBanner)
                    setStatus(hint);
            }
            finally
            {
                if (!disposedRef.Current && reqId == ttsModelReqId.Current)
                    setTtsModelsBusy(false);
            }
        }

        async Task RefreshLlmModelsAsync(LlmProviderSettings settings, bool updateBanner = false)
        {
            var reqId = IncrementReq(llmModelReqId);
            setLlmModelsBusy(true);
            setLlmModelsHint("Detecting LLM models...");
            if (updateBanner)
                setStatus("Detecting LLM models...");

            try
            {
                var result = await services.Llm.ListModelsAsync(settings);
                if (disposedRef.Current || reqId != llmModelReqId.Current)
                    return;

                var models = result.Models.ToArray();
                setLlmModels(models);

                if (models.Length > 0)
                {
                    if (!LlmProviderSettings.IsCliProvider(settings.Provider)
                        && string.IsNullOrWhiteSpace(settings.Model))
                    {
                        setLlmModel(models[0]);
                    }

                    setLlmModelsHint($"{models.Length} model(s) detected.");
                    if (updateBanner)
                        setStatus($"Detected {models.Length} LLM model(s).");
                }
                else
                {
                    var hint = string.IsNullOrWhiteSpace(result.Error)
                        ? "No models detected; enter model manually."
                        : $"Auto-detect unavailable: {result.Error}";
                    setLlmModelsHint(hint);
                    if (updateBanner)
                        setStatus(hint);
                }
            }
            catch (Exception ex)
            {
                if (disposedRef.Current || reqId != llmModelReqId.Current)
                    return;

                var hint = $"Auto-detect failed: {ex.Message}";
                setLlmModels([]);
                setLlmModelsHint(hint);
                if (updateBanner)
                    setStatus(hint);
            }
            finally
            {
                if (!disposedRef.Current && reqId == llmModelReqId.Current)
                    setLlmModelsBusy(false);
            }
        }

        UseEffect(() =>
        {
            disposedRef.Current = false;
            void OnStatusChanged(string s)
            {
                if (!disposedRef.Current)
                    setTtsStatus(s);
            }

            services.Host.TtsStatusChanged += OnStatusChanged;
            setTtsStatus(services.Host.TtsStatus);

            async Task LoadInitialLlmStatusAsync()
            {
                try
                {
                    var initial = await services.Llm.CheckStatusAsync(BuildCurrentLlmSettings());
                    if (!disposedRef.Current)
                        setLlmAuth(initial);
                }
                catch (Exception ex)
                {
                    if (!disposedRef.Current)
                        setLlmAuth(new LlmAuthStatus(false, false, $"Status check failed: {ex.Message}"));
                }
            }

            _ = LoadInitialLlmStatusAsync();
            _ = RefreshTtsModelsAsync(BuildCurrentTtsSettings());
            _ = RefreshLlmModelsAsync(BuildCurrentLlmSettings());

            return () =>
            {
                disposedRef.Current = true;
                services.Host.TtsStatusChanged -= OnStatusChanged;
            };
        }, []);

        async Task CheckLlmAuthAsync(LlmProviderSettings settings, bool updateBanner = false)
        {
            setIsAuthBusy(true);
            if (updateBanner)
                setStatus("Checking LLM provider status...");

            try
            {
                var checkedStatus = await services.Llm.CheckStatusAsync(settings);
                setLlmAuth(checkedStatus);
                if (updateBanner)
                    setStatus(checkedStatus.Summary);
                _ = RefreshLlmModelsAsync(settings);
            }
            catch (Exception ex)
            {
                if (updateBanner)
                    setStatus($"Status check failed: {ex.Message}");
            }
            finally
            {
                setIsAuthBusy(false);
            }
        }

        void OnTtsProviderChanged(int idx)
        {
            var prevKind = TtsProviderSettings.ParseProvider(ttsProvider);
            var nextKind = idx == 1 ? TtsProviderKind.ElevenLabs : TtsProviderKind.OpenAiCompatible;
            if (nextKind == prevKind)
                return;

            var nextProviderKey = nextKind == TtsProviderKind.ElevenLabs ? "elevenlabs" : "openai";
            var nextBaseUrl = string.IsNullOrWhiteSpace(ttsBaseUrl) ||
                string.Equals(ttsBaseUrl.Trim(), TtsProviderSettings.DefaultBaseUrl(prevKind), StringComparison.OrdinalIgnoreCase)
                    ? TtsProviderSettings.DefaultBaseUrl(nextKind)
                    : ttsBaseUrl;
            var nextModel = string.IsNullOrWhiteSpace(ttsModel) ||
                string.Equals(ttsModel.Trim(), TtsProviderSettings.DefaultModel(prevKind), StringComparison.OrdinalIgnoreCase)
                    ? TtsProviderSettings.DefaultModel(nextKind)
                    : ttsModel;
            var nextVoice = string.IsNullOrWhiteSpace(voice) ||
                string.Equals(voice.Trim(), TtsProviderSettings.DefaultVoiceFor(prevKind), StringComparison.OrdinalIgnoreCase)
                    ? TtsProviderSettings.DefaultVoiceFor(nextKind)
                    : voice;

            setTtsProvider(nextProviderKey);
            setTtsBaseUrl(nextBaseUrl);
            setTtsModel(nextModel);
            setVoice(nextVoice);
            setTtsModels([]);
            setTtsCustomModelMode(false);
            _ = RefreshTtsModelsAsync(BuildCurrentTtsSettings(
                providerOverride: nextProviderKey,
                baseUrlOverride: nextBaseUrl,
                modelOverride: nextModel,
                voiceOverride: nextVoice));
        }

        void OnLlmProviderChanged(int idx)
        {
            if (idx < 0 || idx >= LlmProviderKinds.Length)
                return;

            var prevKind = LlmProviderSettings.ParseProvider(llmProvider);
            var nextKind = LlmProviderKinds[idx];
            if (nextKind == prevKind)
                return;

            var nextKey = LlmProviderSettings.ToConfigKey(nextKind);
            var nextModel = llmModel;
            if (!LlmProviderSettings.IsCliProvider(prevKind)
                && LlmProviderSettings.IsCliProvider(nextKind)
                && string.Equals(llmModel.Trim(), "qwen", StringComparison.OrdinalIgnoreCase))
            {
                nextModel = "";
                setLlmModel("");
            }
            else if (LlmProviderSettings.IsCliProvider(prevKind)
                && !LlmProviderSettings.IsCliProvider(nextKind)
                && string.IsNullOrWhiteSpace(llmModel))
            {
                nextModel = "qwen";
                setLlmModel("qwen");
            }

            setLlmProvider(nextKey);
            setLlmAuth(null);
            setLlmModels([]);
            setLlmCustomModelMode(false);
            var nextSettings = BuildCurrentLlmSettings(providerOverride: nextKey, modelOverride: nextModel);
            _ = CheckLlmAuthAsync(nextSettings);
            _ = RefreshLlmModelsAsync(nextSettings);
        }

        async Task PersistLlmConfigAsync()
        {
            services.Config.LlmProvider = llmProvider;
            services.Config.LlmBaseUrl = llmBaseUrl;
            services.Config.LlmApiKey = llmApiKey;
            services.Config.LlmModel = llmModel;
            services.Config.LlmCliPath = llmCliPath;
            await services.Config.SaveAsync();
        }

        async Task LoginLlmAsync()
        {
            var settings = BuildCurrentLlmSettings();
            var label = LlmProviderSettings.DisplayName(settings.Provider);
            setIsAuthBusy(true);
            setStatus($"Opening {label} login... Complete authentication in the opened browser/terminal window.");

            try
            {
                await PersistLlmConfigAsync();
                var auth = await services.Llm.LoginAsync(settings);
                setLlmAuth(auth);
                setStatus($"{label}: {auth.Summary}");
                _ = RefreshLlmModelsAsync(settings);
            }
            catch (Exception ex)
            {
                setStatus($"Login failed: {ex.Message}");
            }
            finally
            {
                setIsAuthBusy(false);
            }
        }

        async Task LogoutLlmAsync()
        {
            var settings = BuildCurrentLlmSettings();
            var label = LlmProviderSettings.DisplayName(settings.Provider);
            setIsAuthBusy(true);
            setStatus($"Signing out from {label}...");

            try
            {
                var auth = await services.Llm.LogoutAsync(settings);
                setLlmAuth(auth);
                setStatus($"{label}: {auth.Summary}");
            }
            catch (Exception ex)
            {
                setStatus($"Logout failed: {ex.Message}");
            }
            finally
            {
                setIsAuthBusy(false);
            }
        }

        async Task InstallLlmCliAsync()
        {
            var settings = BuildCurrentLlmSettings();
            var label = LlmProviderSettings.DisplayName(settings.Provider);
            setIsAuthBusy(true);
            setStatus($"Installing {label}... This may take a minute.");

            try
            {
                await PersistLlmConfigAsync();
                var installResult = await services.Llm.InstallCliAsync(settings);
                setLlmAuth(installResult.Status);
                setStatus(installResult.Summary);
                _ = RefreshLlmModelsAsync(settings);
            }
            catch (Exception ex)
            {
                setStatus($"Install failed: {ex.Message}");
            }
            finally
            {
                setIsAuthBusy(false);
            }
        }

        async Task SaveAsync()
        {
            try
            {
                services.Config.TtsProvider = ttsProvider;
                services.Config.TtsBaseUrl = ttsBaseUrl;
                services.Config.TtsApiKey = ttsApiKey;
                services.Config.TtsModel = ttsModel;
                services.Config.Voice = voice;
                services.Config.LlmProvider = llmProvider;
                services.Config.LlmBaseUrl = llmBaseUrl;
                services.Config.LlmApiKey = llmApiKey;
                services.Config.LlmModel = llmModel;
                services.Config.LlmCliPath = llmCliPath;
                services.Config.AnnotatePromptPath = annotatePromptPath;
                services.Config.ReviewPromptPath = reviewPromptPath;
                services.Config.SidecarUrl = string.IsNullOrWhiteSpace(sidecarUrl)
                    ? "http://127.0.0.1:4200"
                    : sidecarUrl.Trim();
                services.Config.BgmLibraryDir = bgmLibraryDir.Trim();
                services.Config.SceneImagesDir = sceneImagesDir.Trim();
                services.Config.FfmpegPath = ffmpegPath.Trim();
                services.Config.ImageProvider = NormalizeImageProvider(imageProvider);
                services.Config.ImageGoogleApiKey = imageGoogleApiKey.Trim();
                services.Config.ImageComfyUiUrl = imageComfyUiUrl.Trim();
                services.Config.ImageComfyUiCheckpoint = imageComfyUiCheckpoint.Trim();
                services.Config.ImageOutputDir = imageOutputDir.Trim();
                await services.Config.SaveAsync();

                var (_, refreshedMessage) = await services.Host.RefreshTtsStatusAsync();
                var currentLlm = BuildCurrentLlmSettings();
                var refreshedAuth = await services.Llm.CheckStatusAsync(currentLlm);
                setLlmAuth(refreshedAuth);
                setStatus($"Saved configuration. TTS: {refreshedMessage} | LLM: {refreshedAuth.Summary}");
                _ = RefreshTtsModelsAsync(BuildCurrentTtsSettings());
                _ = RefreshLlmModelsAsync(currentLlm);
            }
            catch (Exception ex)
            {
                setStatus($"Save failed: {ex.Message}");
            }
        }

        async Task TestTtsAsync()
        {
            setIsTesting(true);
            setStatus("Testing Cloud TTS connection...");
            try
            {
                var current = BuildCurrentTtsSettings();
                var probe = new TtsGateway(services.Http, () => current);
                var (ok, message) = await probe.TestConnectionAsync();
                setStatus(ok ? $"Connection ready: {message}" : $"Connection check failed: {message}");
                if (ok)
                    _ = RefreshTtsModelsAsync(current);
            }
            catch (Exception ex)
            {
                setStatus($"Test failed: {ex.Message}");
            }
            finally
            {
                setIsTesting(false);
            }
        }

        var isBusy = isTesting || isAuthBusy;

        var ttsProviderKind = TtsProviderSettings.ParseProvider(ttsProvider);
        var ttsProviderIdx = ttsProviderKind == TtsProviderKind.ElevenLabs ? 1 : 0;
        var ttsProviderBadgeLabel = ttsProviderKind == TtsProviderKind.ElevenLabs ? "ElevenLabs" : "OpenAI-compatible";

        var statusLower = ttsStatus.ToLowerInvariant();
        var ttsTone = statusLower.Contains("ready")
            ? BadgeTone.Success
            : statusLower.Contains("error") || statusLower.Contains("unreachable") || statusLower.Contains("fail") || statusLower.Contains("offline")
                ? BadgeTone.Danger
                : BadgeTone.Warning;

        var llmKind = LlmProviderSettings.ParseProvider(llmProvider);
        var llmProviderIdx = Array.IndexOf(LlmProviderKinds, llmKind);
        if (llmProviderIdx < 0)
            llmProviderIdx = 0;
        var llmBadgeLabel = LlmProviderSettings.DisplayName(llmKind);
        var llmTone = GetLlmBadgeTone(llmAuth);
        var isCliLlm = LlmProviderSettings.IsCliProvider(llmKind);

        var headerActions = HStack(8,
            isBusy ? ProgressIndeterminate().Width(100) : Empty(),
            Button("Test TTS Connection", () => _ = TestTtsAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Save Configuration", () => _ = SaveAsync()).PrimaryButton().IsEnabled(!isBusy));

        var ttsStatusCard = StudioUI.Panel(StudioUI.Columns(10,
            (GridSize.Auto, StudioUI.StatusDot(ttsTone)),
            (GridSize.Auto, StudioUI.SectionTitle("Cloud TTS").VAlign(VerticalAlignment.Center)),
            (GridSize.Star(1), StudioUI.MutedText(ttsStatus).VAlign(VerticalAlignment.Center)),
            (GridSize.Auto, StudioUI.Badge(ttsProviderBadgeLabel, BadgeTone.Accent))));

        var llmStatusCard = StudioUI.Panel(StudioUI.Columns(10,
            (GridSize.Auto, StudioUI.StatusDot(llmTone)),
            (GridSize.Auto, StudioUI.SectionTitle("LLM").VAlign(VerticalAlignment.Center)),
            (GridSize.Star(1), StudioUI.MutedText(llmAuth?.Summary ?? "Checking LLM status...").VAlign(VerticalAlignment.Center)),
            (GridSize.Auto, StudioUI.Badge(llmBadgeLabel, BadgeTone.Accent))));

        var ttsPanel = StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("Cloud TTS Provider"),
            VStack(6,
                StudioUI.FieldLabel("Provider"),
                ComboBox(TtsProviderLabels, ttsProviderIdx, OnTtsProviderChanged).StudioInput().HAlign(HorizontalAlignment.Stretch)),
            TextBox(ttsBaseUrl, setTtsBaseUrl,
                    placeholderText: TtsProviderSettings.DefaultBaseUrl(ttsProviderKind),
                    header: "TTS Base URL")
                .StudioInput(),
            PasswordBox(ttsApiKey, setTtsApiKey, placeholderText: "API key")
                .Header("TTS API Key")
                .StudioInput(),
            RenderModelField(
                header: "TTS Model",
                currentModel: ttsModel,
                setModel: setTtsModel,
                placeholder: TtsProviderSettings.DefaultModel(ttsProviderKind),
                detectedModels: ttsModels,
                isLoading: ttsModelsBusy,
                hint: ttsModelsHint,
                allowDefaultEmpty: false,
                isCustomMode: ttsCustomModelMode,
                setCustomMode: setTtsCustomModelMode,
                onRefresh: () => _ = RefreshTtsModelsAsync(BuildCurrentTtsSettings(), updateBanner: true),
                controlsDisabled: isBusy),
            TextBox(voice, setVoice,
                    placeholderText: TtsProviderSettings.DefaultVoiceFor(ttsProviderKind),
                    header: "Default Voice / Voice ID")
                .StudioInput()
        ));

        Element cliAuthCard = Border(
                StudioUI.Columns(10,
                    (GridSize.Auto, StudioUI.StatusDot(llmTone)),
                    (GridSize.Star(1), VStack(2,
                        StudioUI.BodyText(llmAuth?.Summary ?? "Checking CLI status..."),
                        string.IsNullOrWhiteSpace(llmAuth?.ExecutablePath)
                            ? Empty()
                            : StudioUI.MicroText($"CLI: {llmAuth.ExecutablePath}")))))
            .Background(StudioTheme.SurfaceElevated)
            .WithBorder(StudioTheme.Border, 1)
            .CornerRadius(8)
            .Padding(12);

        Element cliActionButtons = llmAuth is { CliFound: false }
            ? HStack(8,
                Button(GetInstallButtonLabel(llmKind), () => _ = InstallLlmCliAsync())
                    .PrimaryButton()
                    .IsEnabled(!isBusy),
                Button("Check Status", () => _ = CheckLlmAuthAsync(BuildCurrentLlmSettings(), updateBanner: true))
                    .SecondaryButton()
                    .IsEnabled(!isBusy))
            : HStack(8,
                Button(GetLoginButtonLabel(llmKind), () => _ = LoginLlmAsync())
                    .PrimaryButton()
                    .IsEnabled(!isBusy),
                Button("Check Status", () => _ = CheckLlmAuthAsync(BuildCurrentLlmSettings(), updateBanner: true))
                    .SecondaryButton()
                    .IsEnabled(!isBusy),
                llmAuth is { SupportsLogout: true, IsAuthenticated: true }
                    ? Button("Logout", () => _ = LogoutLlmAsync())
                        .DangerButton()
                        .IsEnabled(!isBusy)
                    : Empty());

        Element llmConfigFields = isCliLlm
            ? VStack(12,
                cliAuthCard,
                cliActionButtons,
                RenderModelField(
                    header: "Model Override (optional)",
                    currentModel: llmModel,
                    setModel: setLlmModel,
                    placeholder: LlmProviderSettings.DefaultModelPlaceholder(llmKind),
                    detectedModels: llmModels,
                    isLoading: llmModelsBusy,
                    hint: llmModelsHint,
                    allowDefaultEmpty: true,
                    isCustomMode: llmCustomModelMode,
                    setCustomMode: setLlmCustomModelMode,
                    onRefresh: () => _ = RefreshLlmModelsAsync(BuildCurrentLlmSettings(), updateBanner: true),
                    controlsDisabled: isBusy),
                StudioUI.PathInputRow(
                    llmCliPath,
                    setLlmCliPath,
                    llmAuth?.ExecutablePath ?? "(auto-detect on PATH)",
                    "CLI Path (optional — auto-detected)",
                    picked =>
                    {
                        setLlmCliPath(picked);
                        var updated = BuildCurrentLlmSettings(cliPathOverride: picked);
                        _ = CheckLlmAuthAsync(updated, updateBanner: true);
                        _ = RefreshLlmModelsAsync(updated);
                    },
                    isEnabled: !isBusy))
            : VStack(12,
                TextBox(llmBaseUrl, setLlmBaseUrl, placeholderText: "http://localhost:1234/v1", header: "LLM Base URL").StudioInput(),
                PasswordBox(llmApiKey, setLlmApiKey, placeholderText: "API key").Header("LLM API Key").StudioInput(),
                RenderModelField(
                    header: "LLM Model",
                    currentModel: llmModel,
                    setModel: setLlmModel,
                    placeholder: "qwen",
                    detectedModels: llmModels,
                    isLoading: llmModelsBusy,
                    hint: llmModelsHint,
                    allowDefaultEmpty: false,
                    isCustomMode: llmCustomModelMode,
                    setCustomMode: setLlmCustomModelMode,
                    onRefresh: () => _ = RefreshLlmModelsAsync(BuildCurrentLlmSettings(), updateBanner: true),
                    controlsDisabled: isBusy),
                HStack(0,
                    Button("Test LLM Connection", () => _ = CheckLlmAuthAsync(BuildCurrentLlmSettings(), updateBanner: true))
                        .SecondaryButton()
                        .IsEnabled(!isBusy)));

        var llmPanel = StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("LLM Provider & Prompts"),
            VStack(6,
                StudioUI.FieldLabel("LLM Backend"),
                ComboBox(LlmProviderLabels, llmProviderIdx, OnLlmProviderChanged).StudioInput().HAlign(HorizontalAlignment.Stretch)),
            llmConfigFields,
            StudioUI.Divider(),
            StudioUI.PathInputRow(annotatePromptPath, setAnnotatePromptPath, "(default)", "Annotate prompt file", setAnnotatePromptPath),
            StudioUI.PathInputRow(reviewPromptPath, setReviewPromptPath, "(default)", "Review prompt file", setReviewPromptPath),
            TextBox(sidecarUrl, setSidecarUrl, placeholderText: "http://127.0.0.1:4200", header: "LoRA Sidecar URL (optional)").StudioInput()
        ));

        var mediaPanel = StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("Media & Video Export"),
            StudioUI.PathInputRow(
                bgmLibraryDir,
                setBgmLibraryDir,
                services.BgmLibraryDir,
                "BGM library directory (manifest.json + assets)",
                setBgmLibraryDir),
            StudioUI.PathInputRow(
                sceneImagesDir,
                setSceneImagesDir,
                services.SceneImagesDir,
                "Scene images folder (0001.png per chunk, or placeholder.png)",
                setSceneImagesDir),
            StudioUI.PathInputRow(
                ffmpegPath,
                setFfmpegPath,
                "(auto-detect on PATH)",
                "ffmpeg executable path (optional)",
                setFfmpegPath),
            StudioUI.MicroText("BGM mixing is voice-only when the library has no manifest or assets; scene images fall back to placeholder.png. Saved into config.json.")));

        var imageProviderIdx = (imageProvider ?? "none").Trim().ToLowerInvariant() switch
        {
            "gemini" or "google" => 1,
            "comfyui" or "comfy" => 2,
            _ => 0,
        };

        var imagePanel = StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("Scene Images (ImageStudio)"),
            VStack(6,
                StudioUI.FieldLabel("Image Provider"),
                ComboBox(ImageProviderLabels, imageProviderIdx, idx =>
                {
                    if (idx >= 0 && idx < ImageProviderLabels.Length)
                        setImageProvider(idx switch { 1 => "gemini", 2 => "comfyui", _ => "none" });
                }).StudioInput().HAlign(HorizontalAlignment.Stretch)),
            imageProviderIdx == 1
                ? PasswordBox(imageGoogleApiKey, setImageGoogleApiKey, placeholderText: "AI Studio API key")
                    .Header("Google API Key")
                    .StudioInput()
                : imageProviderIdx == 2
                    ? VStack(6,
                        TextBox(imageComfyUiUrl, setImageComfyUiUrl, placeholderText: "http://127.0.0.1:8188", header: "ComfyUI Base URL").StudioInput(),
                        TextBox(imageComfyUiCheckpoint, setImageComfyUiCheckpoint, placeholderText: "(provider default)", header: "Checkpoint (optional)").StudioInput())
                    : StudioUI.MicroText("Image generation is disabled. Pick Gemini (cloud) or ComfyUI (local) to enable the pipeline image stage."),
            StudioUI.PathInputRow(
                imageOutputDir,
                setImageOutputDir,
                Path.Combine(services.ProjectsDir, "images"),
                "Generated images output folder (empty = projects\\images)",
                setImageOutputDir)));

        Element storageWarningCard = !string.IsNullOrWhiteSpace(services.StorageWarning)
            ? Border(
                    StudioUI.Columns(10,
                        (GridSize.Auto, StudioUI.StatusDot(BadgeTone.Warning).VAlign(VerticalAlignment.Top).Margin(0, 4, 0, 0)),
                        (GridSize.Star(1), VStack(4,
                            StudioUI.BodyText(services.StorageWarning),
                            StudioUI.MicroText(
                                $"App-local CLI installs and Codex login (CODEX_HOME) automatically use '{services.DataDir}' when your user profile is read-only. If another external CLI cannot write to your profile, launch AudioNovelify from a standard Windows Terminal / PowerShell outside a restricted sandbox.")))))
                .Background(StudioTheme.SurfaceElevated)
                .WithBorder(StudioTheme.Border, 1)
                .CornerRadius(8)
                .Padding(12)
            : Empty();

        return StudioUI.WorkspacePage(
            "Setup",
            "Configure Cloud TTS provider, one-click CLI or HTTP LLM backend, and prompt templates.",
            headerActions,
            status,
            VStack(16,
                StudioUI.Columns(16,
                    (GridSize.Star(1), ttsStatusCard),
                    (GridSize.Star(1), llmStatusCard)),
                storageWarningCard,
                StudioUI.Columns(16,
                    (GridSize.Star(1), ttsPanel.VAlign(VerticalAlignment.Top)),
                    (GridSize.Star(1), llmPanel.VAlign(VerticalAlignment.Top))),
                mediaPanel,
                imagePanel),
            maxWidth: 1060);
    }

    private static Element RenderModelField(
        string header,
        string currentModel,
        Action<string> setModel,
        string placeholder,
        string[] detectedModels,
        bool isLoading,
        string hint,
        bool allowDefaultEmpty,
        bool isCustomMode,
        Action<bool> setCustomMode,
        Action onRefresh,
        bool controlsDisabled)
    {
        var refreshButton = Button(isLoading ? "..." : "Refresh", onRefresh)
            .SecondaryButton()
            .IsEnabled(!controlsDisabled && !isLoading);

        var items = new List<Element>
        {
            StudioUI.FieldLabel(header),
        };

        if (detectedModels.Length > 0)
        {
            var options = new List<(string Label, string Value, bool IsCustom)>();
            if (allowDefaultEmpty)
                options.Add(("(Default — CLI decides)", string.Empty, IsCustom: false));

            foreach (var model in detectedModels)
                options.Add((model, model, IsCustom: false));

            options.Add(("Custom model...", string.Empty, IsCustom: true));

            var trimmedCurrent = (currentModel ?? string.Empty).Trim();
            var matchedIndex = -1;
            for (var i = 0; i < options.Count - 1; i++)
            {
                if (!options[i].IsCustom
                    && !string.IsNullOrEmpty(options[i].Value)
                    && string.Equals(options[i].Value, trimmedCurrent, StringComparison.OrdinalIgnoreCase))
                {
                    matchedIndex = i;
                    break;
                }
            }

            var showCustomBox = isCustomMode || (!string.IsNullOrEmpty(trimmedCurrent) && matchedIndex < 0);
            var selectedIndex = showCustomBox
                ? options.Count - 1
                : matchedIndex >= 0
                    ? matchedIndex
                    : 0;

            var labels = options.Select(o => o.Label).ToArray();
            var combo = ComboBox(labels, selectedIndex, idx =>
            {
                if (idx < 0 || idx >= options.Count)
                    return;

                var chosen = options[idx];
                if (chosen.IsCustom)
                {
                    setCustomMode(true);
                    return;
                }

                setCustomMode(false);
                setModel(chosen.Value);
            }).StudioInput().HAlign(HorizontalAlignment.Stretch);

            items.Add(StudioUI.Columns(8,
                (GridSize.Star(1), combo),
                (GridSize.Auto, refreshButton)));

            if (showCustomBox)
                items.Add(TextBox(currentModel ?? string.Empty, setModel, placeholderText: placeholder).StudioInput());
        }
        else
        {
            items.Add(StudioUI.Columns(8,
                (GridSize.Star(1), TextBox(currentModel ?? string.Empty, setModel, placeholderText: placeholder).StudioInput()),
                (GridSize.Auto, refreshButton)));
        }

        if (!string.IsNullOrWhiteSpace(hint))
            items.Add(StudioUI.MicroText(hint));

        return VStack(6, items.ToArray());
    }
}
