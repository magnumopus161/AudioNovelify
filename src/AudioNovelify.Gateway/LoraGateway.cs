using System.Net.Http.Json;
using System.Text.Json;

namespace AudioNovelify.Gateway;

public sealed class LoraGateway(HttpClient http, string sidecarBaseUrl)
{
    private string Base => sidecarBaseUrl.TrimEnd('/');

    public async Task<string> StartTrainAsync(LoraTrainRequest req, CancellationToken ct = default)
    {
        var payload = new
        {
            adapter = req.Adapter,
            dataset = req.Dataset,
            epochs = req.Epochs,
            lr = req.Lr,
            lora_r = req.LoraR,
            lora_alpha = req.LoraAlpha,
        };
        using var res = await http.PostAsJsonAsync(Base + "/lora/train", payload, ct);
        res.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return doc.RootElement.GetProperty("jobId").GetString() ?? "";
    }

    public async Task<LoraStatus> GetStatusAsync(string jobId, CancellationToken ct = default)
    {
        // Escape the id: raw interpolation allowed path/traversal injection into the URL.
        using var res = await http.GetAsync(Base + "/lora/status/" + Uri.EscapeDataString(jobId), ct);
        res.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var r = doc.RootElement;
        return new LoraStatus(
            r.GetProperty("status").GetString() ?? "error",
            r.TryGetProperty("progress", out var p) ? p.GetDouble() : 0,
            r.TryGetProperty("adapterId", out var a) ? a.GetString() : null);
    }

    public async Task<IReadOnlyList<LoraModel>> ListModelsAsync(CancellationToken ct = default)
    {
        using var res = await http.GetAsync(Base + "/lora/models", ct);
        res.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return doc.RootElement.EnumerateArray()
            .Select(e => new LoraModel(
                e.GetProperty("adapterId").GetString() ?? "",
                e.GetProperty("name").GetString() ?? ""))
            .ToList();
    }
}
