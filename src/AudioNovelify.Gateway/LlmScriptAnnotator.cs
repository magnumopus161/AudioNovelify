using AudioNovelify.Core;
using System.Text.Json;

namespace AudioNovelify.Gateway;

public sealed class LlmScriptAnnotator(
    ILlmCompletionClient client,
    string systemPrompt,
    string userPromptTemplate)
{
    public LlmScriptAnnotator(
        HttpClient http,
        string baseUrl,
        string apiKey,
        string model,
        string systemPrompt,
        string userPromptTemplate)
        : this(new OpenAiCompatibleLlmClient(http, baseUrl, apiKey, model), systemPrompt, userPromptTemplate)
    {
    }

    public async Task<IReadOnlyList<ScriptChunk>> AnnotateAsync(string bookText, CancellationToken ct = default)
    {
        var content = await client.CompleteAsync(
            systemPrompt,
            userPromptTemplate + "\n\n" + bookText,
            temperature: 0.7,
            ct);
        var json = LlmJsonHelper.ExtractJsonArray(content);
        var list = new List<ScriptChunk>();
        var id = 0;
        using var doc = JsonDocument.Parse(json);
        foreach (var el in doc.RootElement.EnumerateArray())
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
