using AudioNovelify.Gateway;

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

    public void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            var loaded = System.Text.Json.JsonSerializer.Deserialize<ConfigurationStore>(File.ReadAllText(_path));
            if (loaded is null) return;
            LlmBaseUrl = loaded.LlmBaseUrl;
            LlmApiKey = loaded.LlmApiKey;
            LlmModel = loaded.LlmModel;
            Voice = loaded.Voice;
            Aliases = loaded.Aliases;
            VoiceAssignments = loaded.VoiceAssignments;
            AnnotatePromptPath = loaded.AnnotatePromptPath;
            ReviewPromptPath = loaded.ReviewPromptPath;
        }
        catch (System.Text.Json.JsonException) { }
    }

    public AppConfig ToAppConfig(string sidecarBaseUrl, string sidecarPythonExe)
    {
        var annotate = PromptService.Resolve(AnnotatePromptPath,
            AppConfig.DefaultAnnotateSystem, AppConfig.DefaultAnnotateUser);
        var review = PromptService.Resolve(ReviewPromptPath, AppConfig.DefaultReviewSystem, "");
        return new AppConfig(
            LlmBaseUrl, LlmApiKey, LlmModel,
            annotate.System, annotate.User, review.System,
            sidecarBaseUrl, sidecarPythonExe, AppConfig.ResolveScriptPath(""),
            Aliases, VoiceAssignments, new Dictionary<string, string>(), Voice);
    }
}
