using AudioNovelify.Gateway;

namespace AudioNovelify.UI;

public sealed class ConfigurationStore
{
    public string Path { get; set; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AudioNovelify", "config.json");

    public string LlmBaseUrl { get; set; } = "http://localhost:1234/v1";
    public string LlmApiKey { get; set; } = "local";
    public string LlmModel { get; set; } = "qwen";
    public string Voice { get; set; } = "Ryan";
    public Dictionary<string, string> Aliases { get; set; } = new();
    public Dictionary<string, string> VoiceAssignments { get; set; } = new();
    public Dictionary<string, string> AdapterAssignments { get; set; } = new();
    public string AnnotatePromptPath { get; set; } = "";
    public string ReviewPromptPath { get; set; } = "";

    public Task SaveAsync()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var json = System.Text.Json.JsonSerializer.Serialize(this);
        return File.WriteAllTextAsync(Path, json);
    }

    public void Load()
    {
        if (!File.Exists(Path)) return;
        try
        {
            var loaded = System.Text.Json.JsonSerializer.Deserialize<ConfigurationStore>(File.ReadAllText(Path));
            if (loaded is null) return;
            LlmBaseUrl = loaded.LlmBaseUrl;
            LlmApiKey = loaded.LlmApiKey;
            LlmModel = loaded.LlmModel;
            Voice = loaded.Voice;
            Aliases = loaded.Aliases;
            VoiceAssignments = loaded.VoiceAssignments;
            AdapterAssignments = loaded.AdapterAssignments;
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
            Aliases, VoiceAssignments, AdapterAssignments, Voice);
    }
}
