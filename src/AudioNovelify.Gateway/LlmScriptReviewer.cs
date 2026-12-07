using AudioNovelify.Core;
using System.Net.Http.Json;
using System.Text.Json;

namespace AudioNovelify.Gateway;

public sealed class LlmScriptReviewer
{
    private const string DefaultSystemPrompt =
        "Fix emotion labels to match each line's dialogue act. Reply with a JSON array of {id,emotion,intensity,instruct} only.";

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly string _systemPrompt;

    public LlmScriptReviewer(HttpClient http, string baseUrl, string apiKey, string model)
        : this(http, baseUrl, apiKey, model, null)
    {
    }

    public LlmScriptReviewer(HttpClient http, string baseUrl, string apiKey, string model, string? systemPrompt)
    {
        _http = http;
        _baseUrl = baseUrl;
        _apiKey = apiKey;
        _model = model;
        _systemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? DefaultSystemPrompt : systemPrompt;
    }

    public async Task<IReadOnlyList<ScriptChunk>> ReviewAsync(IReadOnlyList<ScriptChunk> chunks, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(chunks.Select(c =>
            new { id = c.Id, speaker = c.Speaker, text = c.Text, emotion = c.Emotion, instruct = c.Instruct }));
        var req = new
        {
            model = _model,
            messages = new object[]
            {
                new { role = "system", content = _systemPrompt },
                new { role = "user", content = payload },
            },
            temperature = 0.3,
        };
        using var msg = new HttpRequestMessage(HttpMethod.Post, _baseUrl.TrimEnd('/') + "/chat/completions");
        msg.Content = JsonContent.Create(req);
        if (!string.IsNullOrEmpty(_apiKey))
            msg.Headers.Add("Authorization", "Bearer " + _apiKey);
        using var res = await _http.SendAsync(msg, ct);
        res.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "[]";
        var byId = chunks.ToDictionary(c => c.Id);
        using var inner = JsonDocument.Parse(content);
        foreach (var el in inner.RootElement.EnumerateArray())
        {
            var id = el.GetProperty("id").GetInt32();
            if (!byId.TryGetValue(id, out var orig))
                continue;
            var emotion = el.TryGetProperty("emotion", out var e) ? e.GetString() ?? orig.Emotion : orig.Emotion;
            if (!Emotion.IsValid(emotion))
                emotion = orig.Emotion;
            byId[id] = orig with
            {
                Emotion = emotion,
                Intensity = el.TryGetProperty("intensity", out var n) ? n.GetDouble() : orig.Intensity,
                Instruct = el.TryGetProperty("instruct", out var s) ? s.GetString() ?? orig.Instruct : orig.Instruct,
            };
        }
        return chunks.Select(c => byId[c.Id]).ToList();
    }
}
