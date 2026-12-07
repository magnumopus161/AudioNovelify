using System.Text.Json;

namespace AudioNovelify.UI;

public sealed class ConfigurationStore
{
    private readonly string _path;

    public ConfigurationStore() : this(null)
    {
    }

    public ConfigurationStore(string? configPath)
    {
        _path = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AudioNovelify", "config.json")
            : configPath;
        Load();
    }

    public string LlmProvider { get; set; } = "openai";
    public string LlmBaseUrl { get; set; } = "http://localhost:1234/v1";
    public string LlmApiKey { get; set; } = "local";
    public string LlmModel { get; set; } = "qwen";
    public string LlmCliPath { get; set; } = "";
    public string TtsProvider { get; set; } = "openai";
    public string TtsBaseUrl { get; set; } = "https://api.openai.com/v1";
    public string TtsApiKey { get; set; } = "";
    public string TtsModel { get; set; } = "gpt-4o-mini-tts";
    public string Voice { get; set; } = "coral";
    public Dictionary<string, string> Aliases { get; set; } = new();
    public Dictionary<string, string> VoiceAssignments { get; set; } = new();
    public string AnnotatePromptPath { get; set; } = "";
    public string ReviewPromptPath { get; set; } = "";
    public string SidecarScriptPath { get; set; } = "";
    public int? ActiveProjectId { get; set; }

    public void Load()
    {
        if (!File.Exists(_path))
            return;

        try
        {
            var json = File.ReadAllText(_path);
            var snapshot = JsonSerializer.Deserialize<ConfigurationSnapshot>(json);
            if (snapshot is null)
                return;

            if (!string.IsNullOrEmpty(snapshot.LlmProvider))
                LlmProvider = snapshot.LlmProvider;
            if (!string.IsNullOrEmpty(snapshot.LlmBaseUrl))
                LlmBaseUrl = snapshot.LlmBaseUrl;
            if (snapshot.LlmApiKey is not null)
                LlmApiKey = snapshot.LlmApiKey;
            if (snapshot.LlmModel is not null)
                LlmModel = snapshot.LlmModel;
            LlmCliPath = snapshot.LlmCliPath ?? "";
            if (!string.IsNullOrEmpty(snapshot.TtsProvider))
                TtsProvider = snapshot.TtsProvider;
            if (!string.IsNullOrEmpty(snapshot.TtsBaseUrl))
                TtsBaseUrl = snapshot.TtsBaseUrl;
            if (snapshot.TtsApiKey is not null)
                TtsApiKey = snapshot.TtsApiKey;
            if (!string.IsNullOrEmpty(snapshot.TtsModel))
                TtsModel = snapshot.TtsModel;
            if (!string.IsNullOrEmpty(snapshot.Voice))
                Voice = snapshot.Voice;
            Aliases = snapshot.Aliases ?? new();
            VoiceAssignments = snapshot.VoiceAssignments ?? new();
            AnnotatePromptPath = snapshot.AnnotatePromptPath ?? "";
            ReviewPromptPath = snapshot.ReviewPromptPath ?? "";
            SidecarScriptPath = snapshot.SidecarScriptPath ?? "";
            ActiveProjectId = snapshot.ActiveProjectId;
        }
        catch (Exception ex)
        {
            // Ignore unreadable or corrupt config files and fall back to defaults.
            System.Diagnostics.Trace.TraceWarning($"Failed to load configuration from '{_path}': {ex.Message}");
        }
    }

    public Task SaveAsync()
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        return File.WriteAllTextAsync(_path, json);
    }

    private sealed class ConfigurationSnapshot
    {
        public string? LlmProvider { get; set; }
        public string? LlmBaseUrl { get; set; }
        public string? LlmApiKey { get; set; }
        public string? LlmModel { get; set; }
        public string? LlmCliPath { get; set; }
        public string? TtsProvider { get; set; }
        public string? TtsBaseUrl { get; set; }
        public string? TtsApiKey { get; set; }
        public string? TtsModel { get; set; }
        public string? Voice { get; set; }
        public Dictionary<string, string>? Aliases { get; set; }
        public Dictionary<string, string>? VoiceAssignments { get; set; }
        public string? AnnotatePromptPath { get; set; }
        public string? ReviewPromptPath { get; set; }
        public string? SidecarScriptPath { get; set; }
        public int? ActiveProjectId { get; set; }
    }
}
