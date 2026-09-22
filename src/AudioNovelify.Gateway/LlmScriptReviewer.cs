using AudioNovelify.Core;
using System.Net.Http.Json;
using System.Text.Json;

namespace AudioNovelify.Gateway;

public sealed class LlmScriptReviewer(HttpClient http, string baseUrl, string apiKey, string model)
{
    public async Task<IReadOnlyList<ScriptChunk>> ReviewAsync(IReadOnlyList<ScriptChunk> chunks, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(chunks.Select(c =>
            new { id = c.Id, speaker = c.Speaker, text = c.Text, emotion = c.Emotion, instruct = c.Instruct }));
        var req = new
        {
            model,
            messages = new object[]
            {
                new { role = "system", content = "Fix emotion labels to match each line's dialogue act. Reply with a JSON array of {id,emotion,intensity,instruct} only." },
                new { role = "user", content = payload },
            },
            temperature = 0.3,
        };
        using var msg = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/chat/completions");
        msg.Content = JsonContent.Create(req);
        if (!string.IsNullOrEmpty(apiKey))
            msg.Headers.Add("Authorization", "Bearer " + apiKey);
        using var res = await http.SendAsync(msg, ct);
        res.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "[]";
        var byId = chunks.ToDictionary(c => c.Id);
        foreach (var el in JsonDocument.Parse(content).RootElement.EnumerateArray())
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
