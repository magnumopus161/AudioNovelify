using AudioNovelify.Core;
using System.Net.Http.Json;

namespace AudioNovelify.Gateway;

public sealed class TtsGateway(HttpClient http, string sidecarBaseUrl)
{
    public async Task<byte[]> SpeakAsync(ScriptChunk chunk, TtsOptions options, CancellationToken ct = default)
    {
        var url = sidecarBaseUrl.TrimEnd('/') + "/tts/speak";
        var referenceWav = string.IsNullOrWhiteSpace(options.ReferenceWavPath) ? null : options.ReferenceWavPath;
        using var res = await http.PostAsJsonAsync(url,
            new
            {
                text = chunk.Text,
                instruct = chunk.Instruct,
                voice = options.Voice,
                seed = options.Seed,
                reference_wav = referenceWav,
            }, ct);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<byte[]> VoiceDesignAsync(string description, string text, CancellationToken ct = default)
    {
        var url = sidecarBaseUrl.TrimEnd('/') + "/tts/voice-design";
        using var res = await http.PostAsJsonAsync(url,
            new { description, text }, ct);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<bool> CheckHealthAsync(CancellationToken ct = default)
    {
        try
        {
            using var res = await http.GetAsync(sidecarBaseUrl.TrimEnd('/') + "/health", ct);
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}
