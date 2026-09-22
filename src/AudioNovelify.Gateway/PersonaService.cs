using System.Net.Http.Json;
using System.Text.Json;

namespace AudioNovelify.Gateway;

public sealed record Persona(string Speaker, string Description, string SampleText);

public sealed class PersonaService(HttpClient http, string baseUrl, string apiKey, string model)
{
    public async Task<Persona> GenerateAsync(string speaker, IReadOnlyList<string> samples, CancellationToken ct = default)
    {
        var req = new
        {
            model,
            messages = new object[]
            {
                new { role = "system", content = "Describe this character's voice for TTS casting. Reply with JSON {description,sample} only." },
                new { role = "user", content = $"Speaker: {speaker}\nLines:\n" + string.Join("\n", samples.Take(20)) },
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
        var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "{}";
        using var inner = JsonDocument.Parse(content);
        var r = inner.RootElement;
        return new Persona(
            speaker,
            r.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
            r.TryGetProperty("sample", out var s) ? s.GetString() ?? samples.FirstOrDefault() ?? "" : samples.FirstOrDefault() ?? "");
    }
}
