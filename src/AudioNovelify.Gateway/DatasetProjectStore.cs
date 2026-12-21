using System.Text.Json;

namespace AudioNovelify.Gateway;

public sealed class DatasetProjectStore(string root)
{
    private readonly object _lock = new();

    public void Create(string name, string description, long seed = 42)
    {
        lock (_lock)
        {
            var dir = ProjectDir(name);
            Directory.CreateDirectory(dir);
            Save(new DatasetProject(name, description, seed, new()));
        }
    }

    public DatasetProject Load(string name)
    {
        lock (_lock)
        {
            var json = File.ReadAllText(Path.Combine(ProjectDir(name), "project.json"));
            return JsonSerializer.Deserialize<DatasetProject>(json)
                ?? throw new InvalidOperationException($"Corrupt project {name}.");
        }
    }

    public void AddSample(string name, string text, string emotion)
    {
        lock (_lock)
        {
            var p = Load(name);
            p.Rows.Add(new DatasetSample(text, emotion, null));
            Save(p);
            File.WriteAllBytes(SamplePath(name, p.Rows.Count - 1), Array.Empty<byte>());
        }
    }

    public void SaveAudio(string name, int index, byte[] wav)
    {
        lock (_lock)
        {
            var p = Load(name);
            // Validate before touching disk: an out-of-range index would throw
            // IndexOutOfRange after the audio file was already written, leaving a
            // stray file with no metadata row.
            if (index < 0 || index >= p.Rows.Count)
                throw new ArgumentOutOfRangeException(
                    nameof(index), $"Sample index {index} is out of range (0..{p.Rows.Count - 1}).");

            p.Rows[index] = p.Rows[index] with { AudioFile = $"sample_{index:D4}.wav" };
            Save(p);
            File.WriteAllBytes(SamplePath(name, index), wav);
        }
    }

    public string SamplePath(string name, int index)
    {
        if (index < 0)
            throw new ArgumentOutOfRangeException(nameof(index), "Sample index must be non-negative.");
        return Path.Combine(ProjectDir(name), $"sample_{index:D4}.wav");
    }

    private string ProjectDir(string name)
    {
        ValidateName(name);
        var dir = Path.GetFullPath(Path.Combine(root, name));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!dir.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !dir.Equals(rootFull, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid project name '{name}': resolves outside the dataset root.", nameof(name));
        }

        return dir;
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Project name must not be empty.", nameof(name));

        foreach (var ch in name)
        {
            // Reject path separators and any character the OS forbids in file names.
            if (ch is '/' or '\\' || char.IsControl(ch) || Path.GetInvalidFileNameChars().Contains(ch))
                throw new ArgumentException($"Invalid project name '{name}': contains a reserved character.", nameof(name));
        }

        if (name is "." or "..")
            throw new ArgumentException($"Invalid project name '{name}'.", nameof(name));
    }

    private void Save(DatasetProject p) =>
        File.WriteAllText(Path.Combine(ProjectDir(p.Name), "project.json"),
            JsonSerializer.Serialize(p, new JsonSerializerOptions { WriteIndented = true }));
}
