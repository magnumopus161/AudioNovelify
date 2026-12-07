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
        using var inner = JsonDocument.Parse(json);
        var r = inner.RootElement;
        return new Persona(
            speaker,
            r.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
            r.TryGetProperty("sample", out var s) ? s.GetString() ?? samples.FirstOrDefault() ?? "" : samples.FirstOrDefault() ?? "");
    }
}
