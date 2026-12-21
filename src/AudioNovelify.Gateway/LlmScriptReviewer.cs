using AudioNovelify.Core;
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
                if (!el.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id))
                {
                    System.Diagnostics.Trace.TraceWarning(
                        $"Reviewer returned an element without a numeric id; skipping it. Raw snippet: {Snippet(json)}");
                    continue;
                }
                if (!byId.TryGetValue(id, out var orig))
                    continue;
                var emotion = el.TryGetProperty("emotion", out var e) ? e.GetString() ?? orig.Emotion : orig.Emotion;
                if (!Emotion.IsValid(emotion))
                    emotion = orig.Emotion;
                byId[id] = orig with
                {
                    Emotion = emotion,
                    Intensity = el.TryGetProperty("intensity", out var n) && n.TryGetDouble(out var nd) ? nd : orig.Intensity,
                    Instruct = el.TryGetProperty("instruct", out var s) ? s.GetString() ?? orig.Instruct : orig.Instruct,
                };
            }
        }
        return chunks.Select(c => byId[c.Id]).ToList();
    }

    private static string Snippet(string text, int max = 200)
    {
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + "...";
    }
}
