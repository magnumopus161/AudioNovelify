namespace AudioNovelify.Gateway;

public sealed record DesignedVoice(string Id, string Name, string Description,
    string SampleText, string AudioFile, string CreatedUtc);

public sealed class DesignLibrary
{
    private static string ManifestPath =>
        Path.Combine(AppPaths.DesignedVoiceDir, "manifest.json");

    public IReadOnlyList<DesignedVoice> Load()
    {
        if (!File.Exists(ManifestPath)) return Array.Empty<DesignedVoice>();
        try
        {
            return System.Text.Json.JsonSerializer
                .Deserialize<List<DesignedVoice>>(File.ReadAllText(ManifestPath))
                ?? new List<DesignedVoice>();
        }
        catch (System.Text.Json.JsonException) { return Array.Empty<DesignedVoice>(); }
    }

    public void Save(IReadOnlyList<DesignedVoice> voices)
    {
        Directory.CreateDirectory(AppPaths.DesignedVoiceDir);
        File.WriteAllText(ManifestPath,
            System.Text.Json.JsonSerializer.Serialize(voices));
    }

    public DesignedVoice Create(string name, string description, string sampleText, byte[] wav)
    {
        Directory.CreateDirectory(AppPaths.DesignedVoiceDir);
        var id = Guid.NewGuid().ToString("N")[..8];
        File.WriteAllBytes(Path.Combine(AppPaths.DesignedVoiceDir, id + ".wav"), wav);
        var voice = new DesignedVoice(id, name, description, sampleText,
            id + ".wav", DateTime.UtcNow.ToString("O"));
        var all = Load().ToList();
        all.Add(voice);
        Save(all);
        return voice;
    }

    public void Delete(string id)
    {
        Save(Load().Where(v => v.Id != id).ToList());
        var f = Path.Combine(AppPaths.DesignedVoiceDir, id + ".wav");
        if (File.Exists(f)) File.Delete(f);
    }
}
