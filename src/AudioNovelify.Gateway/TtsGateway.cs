using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AudioNovelify.Core;

namespace AudioNovelify.Gateway;

public sealed class TtsGateway
{
    private readonly HttpClient _http;
    private readonly Func<TtsProviderSettings> _getSettings;

    public TtsGateway(HttpClient http, string sidecarBaseUrl)
    {
        _http = http;
        var fixedSettings = new TtsProviderSettings(
            TtsProviderKind.LocalSidecar,
            sidecarBaseUrl,
            ApiKey: "",
            Model: "",
            DefaultVoice: "Ryan");
        _getSettings = () => fixedSettings;
    }

    public TtsGateway(HttpClient http, Func<TtsProviderSettings> settingsAccessor)
    {
        _http = http;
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

    private async Task<byte[]> SpeakLocalSidecarAsync(
        string sidecarBaseUrl,
        ScriptChunk chunk,
        TtsOptions options,
        CancellationToken ct)
    {
        var url = sidecarBaseUrl.TrimEnd('/') + "/tts/speak";
        var referenceWav = string.IsNullOrWhiteSpace(options.ReferenceWavPath) ? null : options.ReferenceWavPath;
        using var res = await _http.PostAsJsonAsync(url,
            new
            {
                text = chunk.Text,
                instruct = chunk.Instruct,
                voice = options.Voice,
                seed = options.Seed,
                reference_wav = referenceWav,
            }, ct);
        await EnsureSuccessAsync(res, "Local TTS", ct);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    private async Task<byte[]> VoiceDesignLocalSidecarAsync(
        string sidecarBaseUrl,
        string description,
        string text,
        CancellationToken ct)
    {
        var url = sidecarBaseUrl.TrimEnd('/') + "/tts/voice-design";
        using var res = await _http.PostAsJsonAsync(url,
            new { description, text }, ct);
        await EnsureSuccessAsync(res, "Local VoiceDesign", ct);
        return await res.Content.ReadAsByteArrayAsync(ct);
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

        return await PostOpenAiSpeechAsync(settings, model, voice, chunk.Text, instructions, ct);
    }

    private Task<byte[]> VoiceDesignOpenAiAsync(
        TtsProviderSettings settings,
        string description,
        string text,
        CancellationToken ct)
    {
        var model = FirstNonBlank(settings.Model, "gpt-4o-mini-tts");
        var voice = FirstNonBlank(settings.DefaultVoice, "coral");
        return PostOpenAiSpeechAsync(settings, model, voice, text, description?.Trim() ?? "", ct);
    }

    private async Task<byte[]> PostOpenAiSpeechAsync(
        TtsProviderSettings settings,
        string model,
        string voice,
        string input,
        string instructions,
        CancellationToken ct)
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

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/audio/speech")
        {
            Content = JsonContent.Create(payload),
        };
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());

        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, "OpenAI TTS", ct);
        return await res.Content.ReadAsByteArrayAsync(ct);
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
        var payload = new
        {
            text = chunk.Text,
            model_id = modelId,
            voice_settings = new { stability = 0.5, similarity_boost = 0.75 },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload),
        };
        req.Headers.Add("xi-api-key", apiKey);

        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, "ElevenLabs TTS", ct);
        var raw = await res.Content.ReadAsByteArrayAsync(ct);
        return WrapPcm24kMonoAsWav(raw);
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
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload),
        };
        req.Headers.Add("xi-api-key", apiKey);

        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, "ElevenLabs Voice Design", ct);
        using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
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

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage res,
        string providerName,
        CancellationToken ct)
    {
        if (res.IsSuccessStatusCode)
            return;

        var body = "";
        try
        {
            body = (await res.Content.ReadAsStringAsync(ct)).Trim();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Failed reading {providerName} error response: {ex.Message}");
        }

        if (body.Length > 240)
            body = body[..240] + "...";
        var suffix = string.IsNullOrEmpty(body) ? "" : $": {body}";
        throw new HttpRequestException($"{providerName} returned HTTP {(int)res.StatusCode}{suffix}", null, res.StatusCode);
    }
}
