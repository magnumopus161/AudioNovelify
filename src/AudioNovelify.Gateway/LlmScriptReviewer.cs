using AudioNovelify.Core;
using System.Globalization;
using System.Text.Json;

namespace AudioNovelify.Gateway;

public sealed class LlmScriptReviewer
{
    private const string DefaultSystemPrompt =
        "Fix emotion labels to match each line's dialogue act. Reply with a JSON array of {id,emotion,intensity,instruct} only.";

    private readonly ILlmCompletionClient _client;
    private readonly string _systemPrompt;

    public LlmScriptReviewer(ILlmCompletionClient client, string? systemPrompt = null)
    {
        _client = client;
        _systemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? DefaultSystemPrompt : systemPrompt;
    }

    public LlmScriptReviewer(HttpClient http, string baseUrl, string apiKey, string model)
        : this(http, baseUrl, apiKey, model, null)
    {
    }

    public LlmScriptReviewer(HttpClient http, string baseUrl, string apiKey, string model, string? systemPrompt)
        : this(new OpenAiCompatibleLlmClient(http, baseUrl, apiKey, model), systemPrompt)
    {
    }

    public async Task<IReadOnlyList<ScriptChunk>> ReviewAsync(IReadOnlyList<ScriptChunk> chunks, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(chunks.Select(c =>
            new { id = c.Id, speaker = c.Speaker, text = c.Text, emotion = c.Emotion, instruct = c.Instruct }));
        var content = await _client.CompleteAsync(_systemPrompt, payload, temperature: 0.3, ct);
        var json = LlmJsonHelper.ExtractJsonArray(content);
        var byId = chunks.ToDictionary(c => c.Id);
        JsonDocument inner;
        try
        {
            inner = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Reviewer LLM response was not valid JSON ({ex.Message}). Raw snippet: {Snippet(json)}",
                ex);
        }

        using (inner)
        {
            foreach (var el in inner.RootElement.EnumerateArray())
            {
                if (Number(el, "id") is not double rawId || rawId != Math.Floor(rawId) || rawId is < int.MinValue or > int.MaxValue)
                {
                    System.Diagnostics.Trace.TraceWarning(
                        $"Reviewer returned an element without a numeric id; skipping it. Raw snippet: {Snippet(json)}");
                    continue;
                }
                var id = (int)rawId;
                if (!byId.TryGetValue(id, out var orig))
                    continue;
                var emotion = Text(el, "emotion") ?? orig.Emotion;
                if (!Emotion.IsValid(emotion))
                    emotion = orig.Emotion;
                byId[id] = orig with
                {
                    Emotion = emotion,
                    Intensity = Number(el, "intensity") ?? orig.Intensity,
                    Instruct = Text(el, "instruct") ?? orig.Instruct,
                };
            }
        }
        return chunks.Select(c => byId[c.Id]).ToList();
    }

    // Models do not keep JSON types: numbers arrive quoted and vice versa. A value of the wrong
    // kind is treated as absent instead of failing the whole review.
    private static double? Number(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(
                value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    private static string? Text(JsonElement el, string name) =>
        el.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Snippet(string text, int max = 200)
    {
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + "...";
    }
}
