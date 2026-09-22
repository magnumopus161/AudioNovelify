namespace AudioNovelify.UI;

public sealed class ConfigurationStore
{
    private readonly string _path = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AudioNovelify", "config.json");

    public string LlmBaseUrl { get; set; } = "http://localhost:1234/v1";
    public string LlmApiKey { get; set; } = "local";
    public string LlmModel { get; set; } = "qwen";
    public string Voice { get; set; } = "Ryan";
    public Dictionary<string, string> Aliases { get; set; } = new();
    public Dictionary<string, string> VoiceAssignments { get; set; } = new();
    public string AnnotatePromptPath { get; set; } = "";
    public string ReviewPromptPath { get; set; } = "";

    public Task SaveAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var json = System.Text.Json.JsonSerializer.Serialize(this);
        return File.WriteAllTextAsync(_path, json);
    }
}
