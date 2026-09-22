using AudioNovelify.Core;
using System.Net.Http.Json;
using System.Text.Json;

namespace AudioNovelify.Gateway;

public sealed class LlmScriptAnnotator(
    HttpClient http,
    string baseUrl,
    string apiKey,
    string model,
    string systemPrompt,
    string userPromptTemplate)
{
    public async Task<IReadOnlyList<ScriptChunk>> AnnotateAsync(string bookText, CancellationToken ct = default)
    {
        var req = new
        {
            model,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPromptTemplate + "\n\n" + bookText },
            },
            temperature = 0.7,
        };
        using var msg = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/chat/completions");
        msg.Content = JsonContent.Create(req);
        if (!string.IsNullOrEmpty(apiKey))
            msg.Headers.Add("Authorization", "Bearer " + apiKey);
        using var res = await http.SendAsync(msg, ct);
        res.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "[]";
        var list = new List<ScriptChunk>();
        var id = 0;
        foreach (var el in JsonDocument.Parse(content).RootElement.EnumerateArray())
        {
            var emotion = el.TryGetProperty("emotion", out var e) ? e.GetString() ?? "neutral" : "neutral";
            if (!Emotion.IsValid(emotion))
                emotion = "neutral";
            list.Add(new ScriptChunk(
                id++,
                el.GetProperty("speaker").GetString() ?? "NARRATOR",
                el.GetProperty("text").GetString() ?? "",
                emotion,
                el.TryGetProperty("intensity", out var n) ? n.GetDouble() : 0.5,
                el.TryGetProperty("instruct", out var s) ? s.GetString() ?? "" : "",
                "pending"));
        }
        return list;
    }
}
