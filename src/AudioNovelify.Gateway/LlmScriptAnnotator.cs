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
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Annotator LLM response was not valid JSON ({ex.Message}). Raw snippet: {Snippet(json)}",
                ex);
        }

        using (doc)
        {
        var list = new List<ScriptChunk>();
        var id = 0;
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var emotion = el.TryGetProperty("emotion", out var e) && e.GetString() is { } em && Emotion.IsValid(em)
                ? em
                : "neutral";
            // Malformed elements fall back to safe defaults instead of throwing and
            // failing the whole annotation.
            var speaker = el.TryGetProperty("speaker", out var sp) ? sp.GetString() : null;
            var text = el.TryGetProperty("text", out var tx) ? tx.GetString() : null;
            if (string.IsNullOrWhiteSpace(text))
                continue;
            list.Add(new ScriptChunk(
                id++,
                string.IsNullOrWhiteSpace(speaker) ? "NARRATOR" : speaker!,
                text!,
                emotion,
                el.TryGetProperty("intensity", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetDouble(out var nd) ? nd : 0.5,
                el.TryGetProperty("instruct", out var s) ? s.GetString() ?? "" : "",
                "pending"));
        }
        return list;
        }
    }

    private static string Snippet(string text, int max = 200)
    {
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + "...";
    }
}
