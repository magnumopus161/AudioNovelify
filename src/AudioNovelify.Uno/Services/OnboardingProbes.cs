using AudioNovelify.Gateway;

namespace AudioNovelify.Uno.Services;

/// <summary>Probes the configured LLM backend through <see cref="ProviderHealth"/>.</summary>
public sealed class LlmHealthProbe(HttpClient http, LlmGateway llm, LlmProviderSettings settings) : ILlmProbe
{
    public async Task<ProviderProbeOutcome> ProbeAsync(CancellationToken ct = default)
    {
        // A CLI can list default models while signed out, so check sign-in first.
        var health = new ProviderHealth(http, modelsLister: async (_, s, token) =>
        {
            var auth = await llm.CheckStatusAsync(s, token);
            return auth.IsAuthenticated
                ? await llm.ListModelsAsync(s, token)
                : new ModelDiscoveryResult([], auth.Summary);
        });
        var result = await health.CheckAsync(settings, ct);
        return new ProviderProbeOutcome(
            LlmProviderSettings.DisplayName(settings.Provider), result.Online, Validated: true, result.Error);
    }
}

/// <summary>Probes the configured TTS endpoint.</summary>
public sealed class TtsConnectionProbe(TtsGateway tts) : ITtsProbe
{
    public async Task<ProviderProbeOutcome> ProbeAsync(CancellationToken ct = default)
    {
        var (ok, message) = await tts.TestConnectionAsync(ct);
        return new ProviderProbeOutcome("TTS", ok, Validated: true, ok ? null : message);
    }
}
