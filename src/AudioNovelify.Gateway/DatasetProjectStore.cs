using System.Text.Json;

namespace AudioNovelify.Gateway;

public sealed class DatasetProjectStore(string root)
{
    public void Create(string name, string description, long seed = 42)
    {
        var dir = ProjectDir(name);
        Directory.CreateDirectory(dir);
        Save(new DatasetProject(name, description, seed, new()));
    }

    public DatasetProject Load(string name)
    {
        var json = File.ReadAllText(Path.Combine(ProjectDir(name), "project.json"));
        return JsonSerializer.Deserialize<DatasetProject>(json)
            ?? throw new InvalidOperationException($"Corrupt project {name}.");
    }

    public void AddSample(string name, string text, string emotion)
    {
        var p = Load(name);
        p.Rows.Add(new DatasetSample(text, emotion, null));
        Save(p);
        File.WriteAllBytes(SamplePath(name, p.Rows.Count - 1), Array.Empty<byte>());
    }

    public void SaveAudio(string name, int index, byte[] wav)
    {
        File.WriteAllBytes(SamplePath(name, index), wav);
        var p = Load(name);
        p.Rows[index] = p.Rows[index] with { AudioFile = $"sample_{index:D4}.wav" };
        Save(p);
    }

    public string SamplePath(string name, int index) =>
        Path.Combine(ProjectDir(name), $"sample_{index:D4}.wav");

    private string ProjectDir(string name) => Path.Combine(root, name);

    private void Save(DatasetProject p) =>
        File.WriteAllText(Path.Combine(ProjectDir(p.Name), "project.json"),
            JsonSerializer.Serialize(p, new JsonSerializerOptions { WriteIndented = true }));
}
