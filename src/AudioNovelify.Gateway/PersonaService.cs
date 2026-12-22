using System.Text.Json;

namespace AudioNovelify.Gateway;

public sealed record Persona(string Speaker, string Description, string SampleText);

public sealed class PersonaService(ILlmCompletionClient client)
{
    public PersonaService(HttpClient http, string baseUrl, string apiKey, string model)
        : this(new OpenAiCompatibleLlmClient(http, baseUrl, apiKey, model))
    {
    }

    public async Task<Persona> GenerateAsync(string speaker, IReadOnlyList<string> samples, CancellationToken ct = default)
    {
        var content = await client.CompleteAsync(
            "Describe this character's voice for TTS casting. Reply with JSON {description,sample} only.",
            $"Speaker: {speaker}\nLines:\n" + string.Join("\n", samples.Take(20)),
            temperature: 0.7,
            ct);
        var json = LlmJsonHelper.ExtractJsonObject(content);
        JsonDocument inner;
        try
        {
            inner = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            var snippet = (json ?? string.Empty).Trim();
            if (snippet.Length > 200)
                snippet = snippet[..200] + "...";
            throw new InvalidOperationException(
                $"Persona LLM response was not valid JSON ({ex.Message}). Raw snippet: {snippet}",
                ex);
        }

        using (inner)
        {
            var r = inner.RootElement;
            return new Persona(
                speaker,
                r.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
                r.TryGetProperty("sample", out var s) ? s.GetString() ?? samples.FirstOrDefault() ?? "" : samples.FirstOrDefault() ?? "");
        }
    }

    /// <summary>
    /// Optional structured casting hints for auto-cast (M3, cast-packs F3).
    /// Runs a second small LLM call scoped to casting: never mutates the
    /// persona contract, and degrades to null hints on any failure so a flaky
    /// model response cannot block auto-casting (the AutoCaster scores fine
    /// from name + description alone).
    /// </summary>
    public async Task<CastingHints?> GetCastingHintsAsync(
        string characterName,
        string description,
        CancellationToken ct = default)
    {
        try
        {
            var content = await client.CompleteAsync(
                "Infer casting hints for this character's voice. "
                + "Reply with JSON {genderHint,ageHint,voiceTraits} only. "
                + "genderHint: 'male'|'female'|'' ; ageHint: 'child'|'young adult'|'adult'|'senior'|'' ; "
                + "voiceTraits: up to 4 short descriptors like 'warm','deep','raspy'.",
                $"Character: {characterName}\nDescription: {(description ?? "").Trim()}",
                temperature: 0.2,
                ct);
            return ParseCastingHints(content);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"Casting hints unavailable for '{characterName}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Defensive parse of the casting-hints JSON. Tolerates markdown fences,
    /// surrounding prose, missing fields, wrong types (numbers/arrays where
    /// strings are expected are ignored) and entirely invalid JSON - the
    /// result is best-effort hints, never a throw.
    /// </summary>
    internal static CastingHints? ParseCastingHints(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var json = LlmJsonHelper.ExtractJsonObject(raw);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                return null;

            string? Gender() => root.TryGetProperty("genderHint", out var g) && g.ValueKind == System.Text.Json.JsonValueKind.String
                ? EmptyToNull(g.GetString())
                : null;
            string? Age() => root.TryGetProperty("ageHint", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.String
                ? EmptyToNull(a.GetString())
                : null;

            var traits = new List<string>();
            if (root.TryGetProperty("voiceTraits", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in t.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var trait = item.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(trait))
                            traits.Add(trait!);
                    }
                }
            }

            var genderHint = Gender();
            var ageHint = Age();
            if (genderHint is null && ageHint is null && traits.Count == 0)
                return null;

            return new CastingHints(genderHint, ageHint, traits);
        }
    }

    private static string? EmptyToNull(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
