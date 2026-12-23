using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AudioNovelify.Core;
using AudioNovelify.TtsResilience;

namespace AudioNovelify.Gateway;

public sealed class TtsGateway
{
    private readonly HttpClient _http;
    private readonly Func<TtsProviderSettings> _getSettings;
    // Every speech / voice-design request goes through here: retry with backoff,
    // Retry-After, per-attempt timeout and a minimum interval between sends.
    private readonly ResilientTtsSender _sender;

    /// <summary>Upper bound on a connectivity probe (the TTS client may have no timeout of its own).</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    public TtsGateway(HttpClient http, string sidecarBaseUrl, TtsResilienceOptions? resilience = null)
    {
        _http = http;
        _sender = new ResilientTtsSender(http, resilience);
        var fixedSettings = new TtsProviderSettings(
            TtsProviderKind.LocalSidecar,
            sidecarBaseUrl,
            ApiKey: "",
            Model: "",
            DefaultVoice: "Ryan");
        _getSettings = () => fixedSettings;
    }

    public TtsGateway(HttpClient http, Func<TtsProviderSettings> settingsAccessor, TtsResilienceOptions? resilience = null)
    {
        _http = http;
        _sender = new ResilientTtsSender(http, resilience);
        _getSettings = settingsAccessor;
    }

    public Task<byte[]> SpeakAsync(ScriptChunk chunk, TtsOptions options, CancellationToken ct = default)
    {
        var settings = _getSettings();
        return settings.Provider switch
        {
            TtsProviderKind.OpenAiCompatible => SpeakOpenAiAsync(settings, chunk, options, ct),
            TtsProviderKind.ElevenLabs => SpeakElevenLabsAsync(settings, chunk, options, ct),
            _ => SpeakLocalSidecarAsync(settings.BaseUrl, chunk, options, ct),
        };
    }

    // ---------------------------------------------------------------------
    // Render directive construction (Core.EmotionProsodyMapper wiring)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Maps (chunk emotion, intensity, language, cast presets) to a provider
    /// render directive. The provider kind decides which fields survive:
    /// ElevenLabs gets style/exaggeration/stability knobs; other providers
    /// keep the instruct text as their only style channel. A deterministic
    /// seed hint is attached unless the caller supplied an explicit take seed.
    /// </summary>
    internal static RenderDirective BuildDirective(
        ScriptChunk chunk,
        TtsOptions options,
        RenderProviderKind providerKind)
    {
        // Pass the raw language label: the mapper lower-cases it itself,
        // and only suppresses the language hint for the canonical "en".
        var request = new ProsodyRequest(
            Emotion: chunk.Emotion,
            Intensity: chunk.Intensity,
            Language: options.Language,
            DefaultInstruct: chunk.Instruct);
        var directive = EmotionProsodyMapper.Map(
            request, providerKind, options.EmotionPresets);

        var seed = options.TakeSeed
            ?? EmotionProsodyMapper.ComputeSeedHint(chunk.Text, chunk.Speaker, chunk.Emotion, chunk.Intensity);
        return directive with { SeedHint = seed };
    }

    /// <summary>
    /// Maps the UI-level language label ("English", "Tiếng Việt", ... or a
    /// bare/BCP-47 code) to the engine's BCP-47 code. Null keeps the engine's
    /// own inference (voice-name prefix, else the default lane).
    /// </summary>
    internal static string? NormalizeLanguage(string? language)
    {
        var trimmed = (language ?? "").Trim();
        if (trimmed.Length == 0)
            return null;
        return LanguageMap.TryGetValue(trimmed.ToLowerInvariant(), out var code)
            ? code
            : trimmed;
    }

    private static readonly Dictionary<string, string> LanguageMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = "en-US",
            ["english"] = "en-US",
            ["en-us"] = "en-US",
            ["en-gb"] = "en-GB",
            ["vi"] = "vi-VN",
            ["vi-vn"] = "vi-VN",
            ["vietnamese"] = "vi-VN",
            ["tiếng việt"] = "vi-VN",
            ["zh"] = "zh-CN",
            ["zh-cn"] = "zh-CN",
            ["chinese"] = "zh-CN",
            ["ja"] = "ja-JP",
            ["jp"] = "ja-JP",
            ["japanese"] = "ja-JP",
            ["ko"] = "ko-KR",
            ["korean"] = "ko-KR",
        };

    public Task<byte[]> VoiceDesignAsync(string description, string text, CancellationToken ct = default)
    {
        var settings = _getSettings();
        return settings.Provider switch
        {
            TtsProviderKind.OpenAiCompatible => VoiceDesignOpenAiAsync(settings, description, text, ct),
            TtsProviderKind.ElevenLabs => VoiceDesignElevenLabsAsync(settings, description, text, ct),
            _ => VoiceDesignLocalSidecarAsync(settings.BaseUrl, description, text, ct),
        };
    }

    public async Task<bool> CheckHealthAsync(CancellationToken ct = default) =>
        (await TestConnectionAsync(ct)).Ok;

    public async Task<(bool Ok, string Message)> TestConnectionAsync(CancellationToken ct = default)
    {
        var settings = _getSettings();
        var baseUrl = (settings.BaseUrl ?? "").Trim().TrimEnd('/');

        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(ProbeTimeout);
        ct = probe.Token;

        try
        {
            switch (settings.Provider)
            {
                case TtsProviderKind.OpenAiCompatible:
                {
                    if (string.IsNullOrWhiteSpace(baseUrl))
                        return (false, "Configure TTS Base URL in Setup");
                    if (string.IsNullOrWhiteSpace(settings.ApiKey) &&
                        baseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase))
                        return (false, "Cloud TTS: API key required (configure in Setup)");

                    using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
                    if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());
                    using var res = await _http.SendAsync(req, ct);
                    return res.IsSuccessStatusCode
                        ? (true, "Cloud TTS ready (OpenAI-compatible)")
                        : (false, $"Cloud TTS error (HTTP {(int)res.StatusCode})");
                }
                case TtsProviderKind.ElevenLabs:
                {
                    if (string.IsNullOrWhiteSpace(baseUrl))
                        return (false, "Configure TTS Base URL in Setup");
                    if (string.IsNullOrWhiteSpace(settings.ApiKey))
                        return (false, "Cloud TTS: ElevenLabs API key required (configure in Setup)");

                    using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/voices");
                    req.Headers.Add("xi-api-key", settings.ApiKey.Trim());
                    using var res = await _http.SendAsync(req, ct);
                    return res.IsSuccessStatusCode
                        ? (true, "Cloud TTS ready (ElevenLabs)")
                        : (false, $"Cloud TTS error (HTTP {(int)res.StatusCode})");
                }
                default:
                {
                    if (string.IsNullOrWhiteSpace(baseUrl))
                        return (false, "Configure sidecar URL in Setup");

                    using var res = await _http.GetAsync($"{baseUrl}/health", ct);
                    return res.IsSuccessStatusCode
                        ? (true, $"Local sidecar ready ({baseUrl})")
                        : (false, $"Local sidecar error (HTTP {(int)res.StatusCode})");
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"TTS connectivity check failed ({settings.Provider}): {ex.Message}");
            return (false, $"Cloud TTS unreachable ({ex.Message})");
        }
    }

    /// <summary>
    /// Queries available speech synthesis models from the configured Cloud TTS endpoint.
    /// </summary>
    public async Task<ModelDiscoveryResult> ListModelsAsync(
        TtsProviderSettings? overrideSettings = null,
        CancellationToken ct = default)
    {
        var settings = overrideSettings ?? _getSettings();
        var baseUrl = (settings.BaseUrl ?? "").Trim().TrimEnd('/');

        if (settings.Provider == TtsProviderKind.LocalSidecar)
            return new ModelDiscoveryResult([]);

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new ModelDiscoveryResult(
                [],
                settings.Provider == TtsProviderKind.ElevenLabs
                    ? "Configure ElevenLabs Base URL first."
                    : "Configure TTS Base URL first.");
        }

        if (settings.Provider == TtsProviderKind.ElevenLabs && string.IsNullOrWhiteSpace(settings.ApiKey))
            return new ModelDiscoveryResult([], "Enter ElevenLabs API key to load models.");

        if (settings.Provider == TtsProviderKind.OpenAiCompatible
            && string.IsNullOrWhiteSpace(settings.ApiKey)
            && baseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase))
        {
            return new ModelDiscoveryResult([], "Enter OpenAI API key to load models.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
            if (settings.Provider == TtsProviderKind.ElevenLabs)
                req.Headers.Add("xi-api-key", settings.ApiKey.Trim());
            else if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());

            using var res = await _http.SendAsync(req, linked.Token);
            if (!res.IsSuccessStatusCode)
                return new ModelDiscoveryResult([], $"HTTP {(int)res.StatusCode} ({res.ReasonPhrase})");

            var body = await res.Content.ReadAsStringAsync(linked.Token);
            if (settings.Provider == TtsProviderKind.ElevenLabs)
            {
                var elevenModels = LlmJsonHelper.ParseElevenLabsModelsJson(body);
                return elevenModels.Count > 0
                    ? new ModelDiscoveryResult(elevenModels)
                    : new ModelDiscoveryResult([], "No TTS models returned.");
            }

            var allModels = LlmJsonHelper.ParseOpenAiModelsJson(body);
            if (allModels.Count == 0)
                return new ModelDiscoveryResult([], "No models returned.");

            var ttsModels = allModels.Where(IsLikelyTtsModel).ToList();
            var selected = (ttsModels.Count > 0 ? ttsModels : allModels)
                .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return new ModelDiscoveryResult(selected);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            Trace.TraceWarning($"TTS model discovery timed out ({settings.Provider}): {ex.Message}");
            return new ModelDiscoveryResult([], "Model request timed out.");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"TTS model discovery failed ({settings.Provider}): {ex.Message}");
            return new ModelDiscoveryResult([], ex.Message);
        }
    }

    private static bool IsLikelyTtsModel(string modelId)
    {
        if (modelId.Contains("whisper", StringComparison.OrdinalIgnoreCase)
            || modelId.Contains("transcribe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] markers =
        [
            "tts", "speech", "audio", "kokoro", "cosyvoice", "chatterbox",
            "orpheus", "fish", "bark", "xtts", "f5", "spark", "vits", "piper", "eleven",
        ];

        foreach (var marker in markers)
        {
            if (modelId.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static byte[] WrapPcm24kMonoAsWav(byte[] data)
    {
        if (data.Length >= 4 &&
            data[0] == (byte)'R' &&
            data[1] == (byte)'I' &&
            data[2] == (byte)'F' &&
            data[3] == (byte)'F')
            return data;

        const int sampleRate = 24000;
        const short channels = 1;
        const short bitsPerSample = 16;
        const int byteRate = sampleRate * channels * (bitsPerSample / 8);
        const short blockAlign = channels * (bitsPerSample / 8);

        var wav = new byte[44 + data.Length];
        using var ms = new MemoryStream(wav, writable: true);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: false);
        bw.Write("RIFF"u8);
        bw.Write(36 + data.Length);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write("data"u8);
        bw.Write(data.Length);
        bw.Write(data);
        return wav;
    }

    internal sealed record SidecarProsody(
        [property: JsonPropertyName("rate")] string Rate,
        [property: JsonPropertyName("pitch")] string Pitch);

    private async Task<byte[]> SpeakLocalSidecarAsync(
        string sidecarBaseUrl,
        ScriptChunk chunk,
        TtsOptions options,
        CancellationToken ct)
    {
        var url = sidecarBaseUrl.TrimEnd('/') + "/tts/speak";
        var referenceWav = string.IsNullOrWhiteSpace(options.ReferenceWavPath) ? null : options.ReferenceWavPath;
        var directive = BuildDirective(chunk, options, RenderProviderKind.Generic);

        // Legacy snake_case wire contract, unchanged. Additive M1 fields are
        // omitted entirely when not applicable so legacy consumers see the
        // exact old payload shape (blank language omitted -> engine infers).
        var payload = new Dictionary<string, object?>
        {
            ["text"] = chunk.Text,
            ["instruct"] = directive.Instruct,
            ["voice"] = options.Voice,
            ["seed"] = options.Seed,
            ["reference_wav"] = referenceWav,
            ["prosody"] = BuildSidecarProsody(directive),
            ["take_seed"] = directive.SeedHint,
            ["language"] = NormalizeLanguage(options.Language),
        };
        foreach (var key in new[] { "seed", "reference_wav", "prosody", "take_seed", "language" })
            if (payload[key] is null)
                payload.Remove(key);
        return await _sender.SendAsync(() => JsonPost(url, payload), "Local TTS", ct, chunk);
    }

    /// <summary>
    /// Translates the directive's speed multiplier and semitone pitch offset
    /// into the engine's edge-tts prosody strings (rate '+X%', pitch '+XHz').
    /// Null when the directive carries no deviation, so the engine keeps its
    /// own defaults.
    /// </summary>
    internal static SidecarProsody? BuildSidecarProsody(RenderDirective directive)
    {
        var ratePct = Math.Round((directive.Speed - 1.0) * 100.0);
        var pitchHz = Math.Round(directive.PitchOffset);
        if (ratePct == 0 && pitchHz == 0)
            return null;
        return new SidecarProsody(
            Rate: Sign(ratePct) + ratePct.ToString(CultureInfo.InvariantCulture) + "%",
            Pitch: Sign(pitchHz) + pitchHz.ToString(CultureInfo.InvariantCulture) + "Hz");
    }

    private static string Sign(double value) => value >= 0 ? "+" : "-";

    private async Task<byte[]> VoiceDesignLocalSidecarAsync(
        string sidecarBaseUrl,
        string description,
        string text,
        CancellationToken ct)
    {
        var url = sidecarBaseUrl.TrimEnd('/') + "/tts/voice-design";
        return await _sender.SendAsync(
            () => JsonPost(url, new { description, text }), "Local VoiceDesign", ct);
    }

    private async Task<byte[]> SpeakOpenAiAsync(
        TtsProviderSettings settings,
        ScriptChunk chunk,
        TtsOptions options,
        CancellationToken ct)
    {
        var model = FirstNonBlank(settings.Model, "gpt-4o-mini-tts");
        var voice = FirstNonBlank(options.Voice, settings.DefaultVoice, "coral");
        var instructions = !string.IsNullOrWhiteSpace(chunk.Instruct)
            ? chunk.Instruct.Trim()
            : !string.IsNullOrWhiteSpace(chunk.Emotion) &&
              !string.Equals(chunk.Emotion, "neutral", StringComparison.OrdinalIgnoreCase)
                ? $"Speak with {chunk.Emotion} emotion."
                : "";

        var reference = TtsCapabilities.IsQwen3Tts(model) ? options.ReferenceWavPath : "";
        return await PostOpenAiSpeechAsync(settings, model, voice, chunk.Text, instructions, ct, chunk, reference);
    }

    private Task<byte[]> VoiceDesignOpenAiAsync(
        TtsProviderSettings settings,
        string description,
        string text,
        CancellationToken ct)
    {
        var model = FirstNonBlank(settings.Model, "gpt-4o-mini-tts");
        var voice = FirstNonBlank(settings.DefaultVoice, "coral");
        if (TtsCapabilities.IsQwen3Tts(model))
        {
            var baseUrl = RequireBaseUrl(settings.BaseUrl, "OpenAI-compatible TTS");
            var payload = new Dictionary<string, object> { ["input"] = text, ["instructions"] = description?.Trim() ?? "" };
            return _sender.SendAsync(
                () => Authorized(JsonPost($"{baseUrl}/audio/design", payload), settings), "Voice design", ct);
        }

        return PostOpenAiSpeechAsync(settings, model, voice, text, description?.Trim() ?? "", ct);
    }

    private async Task<byte[]> PostOpenAiSpeechAsync(
        TtsProviderSettings settings,
        string model,
        string voice,
        string input,
        string instructions,
        CancellationToken ct,
        ScriptChunk? chunk = null,
        string referenceWavPath = "")
    {
        var baseUrl = RequireBaseUrl(settings.BaseUrl, "OpenAI-compatible TTS");
        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["input"] = input,
            ["voice"] = voice,
            ["response_format"] = "wav",
        };
        if (!string.IsNullOrWhiteSpace(instructions) && SupportsOpenAiInstructions(model))
            payload["instructions"] = instructions;
        if (!string.IsNullOrWhiteSpace(referenceWavPath))
        {
            if (!File.Exists(referenceWavPath))
                throw new InvalidOperationException($"Reference WAV not found: {referenceWavPath}");
            // Sent with every request, so a server that scaled down has nothing to remember.
            payload["ref_audio"] = Convert.ToBase64String(await File.ReadAllBytesAsync(referenceWavPath, ct));
            var transcript = Path.ChangeExtension(referenceWavPath, ".txt");
            if (File.Exists(transcript))
                payload["ref_text"] = (await File.ReadAllTextAsync(transcript, ct)).Trim();
        }

        return await _sender.SendAsync(
            () => Authorized(JsonPost($"{baseUrl}/audio/speech", payload), settings), "OpenAI TTS", ct, chunk);
    }

    private static HttpRequestMessage Authorized(HttpRequestMessage request, TtsProviderSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());
        return request;
    }

    private async Task<byte[]> SpeakElevenLabsAsync(
        TtsProviderSettings settings,
        ScriptChunk chunk,
        TtsOptions options,
        CancellationToken ct)
    {
        var baseUrl = RequireBaseUrl(settings.BaseUrl, "ElevenLabs");
        var apiKey = RequireApiKey(settings.ApiKey, "ElevenLabs");
        var voiceId = FirstNonBlank(options.Voice, settings.DefaultVoice);
        if (string.IsNullOrWhiteSpace(voiceId))
            throw new InvalidOperationException("ElevenLabs Voice ID is required.");

        var modelId = FirstNonBlank(settings.Model, "eleven_multilingual_v2");
        var url = $"{baseUrl}/text-to-speech/{Uri.EscapeDataString(voiceId)}?output_format=pcm_24000";
        var directive = BuildDirective(chunk, options, RenderProviderKind.ElevenLabs);

        // Per-request voice_settings are additive: every field is optional,
        // style/exaggeration/stability only appear when the mapper produced
        // them, and speed/seed ride along only when set.
        var voiceSettings = new Dictionary<string, object>
        {
            ["stability"] = directive.Stability ?? 0.5,
            ["similarity_boost"] = 0.75,
        };
        if (directive.Style is double style)
            voiceSettings["style"] = style;
        if (directive.Exaggeration is double exaggeration)
            voiceSettings["exaggeration"] = exaggeration;

        var payload = new Dictionary<string, object>
        {
            ["text"] = chunk.Text,
            ["model_id"] = modelId,
            ["voice_settings"] = voiceSettings,
        };
        if (Math.Abs(directive.Speed - 1.0) > 0.005)
            payload["speed"] = directive.Speed;
        if (directive.SeedHint is int seedHint)
            payload["seed"] = seedHint;

        return await _sender.SendAsync(
            () => ElevenLabsPost(url, apiKey, payload),
            "ElevenLabs TTS", ct, chunk, WrapPcm24kMonoAsWav);
    }

    private async Task<byte[]> VoiceDesignElevenLabsAsync(
        TtsProviderSettings settings,
        string description,
        string text,
        CancellationToken ct)
    {
        var baseUrl = RequireBaseUrl(settings.BaseUrl, "ElevenLabs");
        var apiKey = RequireApiKey(settings.ApiKey, "ElevenLabs");

        var trimmedText = text?.Trim() ?? "";
        var payload = new Dictionary<string, object>
        {
            ["voice_description"] = description,
        };
        if (trimmedText.Length >= 100 && trimmedText.Length <= 1000)
            payload["text"] = trimmedText;
        else
            payload["auto_generate_text"] = true;

        var url = $"{baseUrl}/text-to-voice/design?output_format=pcm_24000";
        var body = await _sender.SendAsync(
            () => ElevenLabsPost(url, apiKey, payload), "ElevenLabs Voice Design", ct);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("previews", out var previews) || previews.GetArrayLength() == 0)
            throw new InvalidOperationException("ElevenLabs Voice Design returned no audio previews.");

        var audioB64 = previews[0].GetProperty("audio_base_64").GetString() ?? "";
        if (string.IsNullOrWhiteSpace(audioB64))
            throw new InvalidOperationException("ElevenLabs Voice Design preview audio_base_64 was empty.");

        return WrapPcm24kMonoAsWav(Convert.FromBase64String(audioB64));
    }

    private static bool SupportsOpenAiInstructions(string model) =>
        !string.Equals(model, "tts-1", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(model, "tts-1-hd", StringComparison.OrdinalIgnoreCase);

    // style_prompt is a v3-only request field; sending it to multilingual models
    // is rejected, so the mapped instruct text is only forwarded for v3-family models.
    private static bool SupportsElevenLabsStyleInstruction(string model) =>
        model.StartsWith("eleven_v3", StringComparison.OrdinalIgnoreCase) ||
        model.StartsWith("eleven_flash_v3", StringComparison.OrdinalIgnoreCase);

    private static string RequireBaseUrl(string? baseUrl, string providerName)
    {
        var trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new InvalidOperationException($"{providerName} Base URL is required.");
        return trimmed;
    }

    private static string RequireApiKey(string? apiKey, string providerName)
    {
        var trimmed = (apiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new InvalidOperationException($"{providerName} API key is required.");
        return trimmed;
    }

    private static string FirstNonBlank(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate.Trim();
        }
        return "";
    }

    private static HttpRequestMessage JsonPost<T>(string url, T payload) =>
        new(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };

    private static HttpRequestMessage ElevenLabsPost(string url, string apiKey, Dictionary<string, object> payload)
    {
        var req = JsonPost(url, payload);
        req.Headers.Add("xi-api-key", apiKey);
        return req;
    }
}
