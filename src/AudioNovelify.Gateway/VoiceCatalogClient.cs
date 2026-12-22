using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace AudioNovelify.Gateway;

/// <summary>
/// One voice entry from a provider voice catalog (M3 auto-cast, cast-packs F3).
/// Field names mirror the ElevenLabs shared-voice library shape
/// (GET /v2/voices -> { voices: [ ... ] }) with optional extras so
/// parsers can stay forgiving about missing or renamed fields.
/// </summary>
public sealed record CatalogVoice(
    string VoiceId,
    string Name,
    string Gender,
    string Age,
    string Description,
    IReadOnlyList<string> Tags,
    int UseCount);

/// <summary>
/// Outcome of a catalog fetch: an empty list plus a friendly message instead
/// of an exception. The UI must be able to render auto-cast states without
/// try/catch gymnastics (no key configured, 401, unreachable host, ...).
/// </summary>
public sealed record VoiceCatalogResult(
    IReadOnlyList<CatalogVoice> Voices,
    string? Error = null)
{
    public static VoiceCatalogResult Success(IReadOnlyList<CatalogVoice> voices) => new(voices);
    public static VoiceCatalogResult Failure(string message) => new([], message);
}

/// <summary>
/// Fetches a voice catalog for auto-casting (M3, cast-packs F3).
/// Only ElevenLabs has a shared-voice catalog today; every other provider
/// degrades to an empty catalog with an explanatory message and never throws
/// to the UI. Authentication follows the existing TtsGateway semantics:
/// xi-api-key header on the ElevenLabs lane, base URL from TtsProviderSettings.
/// </summary>
public sealed class VoiceCatalogClient
{
    private readonly HttpClient _http;
    private readonly Func<TtsProviderSettings> _getSettings;

    /// <summary>Catalog listing endpoint (shared voice library) relative to the ElevenLabs base URL.</summary>
    internal const string VoicesPath = "/voices";

    /// <summary>Upper bound on entries returned by ListAsync.</summary>
    public const int MaxVoices = 100;

    public VoiceCatalogClient(HttpClient http, Func<TtsProviderSettings> getSettings)
    {
        _http = http;
        _getSettings = getSettings;
    }

    public async Task<VoiceCatalogResult> ListAsync(CancellationToken ct = default)
    {
        var settings = _getSettings();

        if (settings.Provider != TtsProviderKind.ElevenLabs)
            return VoiceCatalogResult.Failure(
                "Voice catalog search is only available with the ElevenLabs provider. "
                + "Other providers support persona voice design instead.");

        var baseUrl = (settings.BaseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
            return VoiceCatalogResult.Failure("Configure ElevenLabs Base URL in Setup first.");

        var apiKey = (settings.ApiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            return VoiceCatalogResult.Failure("Enter the ElevenLabs API key to load the voice catalog.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            var url = $"{baseUrl}{VoicesPath}?page_size={MaxVoices}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("xi-api-key", apiKey);

            using var res = await _http.SendAsync(req, linked.Token);
            if (!res.IsSuccessStatusCode)
                return VoiceCatalogResult.Failure($"Voice catalog request failed (HTTP {(int)res.StatusCode}).");

            var body = await res.Content.ReadAsStringAsync(linked.Token);
            var voices = ParseCatalogJson(body);
            return voices.Count > 0
                ? VoiceCatalogResult.Success(voices)
                : VoiceCatalogResult.Failure("No voices returned by the catalog.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            Trace.TraceWarning($"Voice catalog request timed out: {ex.Message}");
            return VoiceCatalogResult.Failure("Voice catalog request timed out.");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Voice catalog fetch failed: {ex.Message}");
            return VoiceCatalogResult.Failure($"Voice catalog unreachable ({ex.Message})");
        }
    }

    /// <summary>
    /// Parses the shared-voice library payload ({ voices: [...] }, tolerating a
    /// bare array or a "data" wrapper). Defensive: unknown fields are ignored
    /// and malformed entries are skipped rather than failing the whole list.
    /// </summary>
    internal static IReadOnlyList<CatalogVoice> ParseCatalogJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement array;
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
                array = root;
            else if (root.ValueKind == JsonValueKind.Object
                && ((root.TryGetProperty("voices", out array) && array.ValueKind == JsonValueKind.Array)
                    || (root.TryGetProperty("data", out array) && array.ValueKind == JsonValueKind.Array)))
            {
                // resolved above
            }
            else
            {
                return [];
            }

            var results = new List<CatalogVoice>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var voiceId = GetString(item, "voice_id") ?? GetString(item, "voiceId") ?? GetString(item, "id");
                if (string.IsNullOrWhiteSpace(voiceId) || !seen.Add(voiceId!.Trim()))
                    continue;

                var tags = new List<string>();
                if (item.TryGetProperty("tags", out var tagsProp) && tagsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in tagsProp.EnumerateArray())
                        if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                            tags.Add(t.GetString()!.Trim());
                }

                results.Add(new CatalogVoice(
                    VoiceId: voiceId!.Trim(),
                    Name: GetString(item, "name") ?? "",
                    Gender: GetString(item, "gender") ?? "",
                    Age: GetString(item, "age") ?? "",
                    Description: GetString(item, "description") ?? "",
                    Tags: tags,
                    UseCount: item.TryGetProperty("use_count", out var useCount)
                        && useCount.ValueKind == JsonValueKind.Number
                            ? useCount.GetInt32()
                            : 0));
            }

            return results;
        }
        catch (JsonException ex)
        {
            Trace.TraceInformation($"Unable to parse voice catalog JSON: {ex.Message}");
            return [];
        }
    }

    private static string? GetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}