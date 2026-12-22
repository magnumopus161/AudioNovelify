using System.Security.Cryptography;
using System.Text.Json;

namespace AudioNovelify.UI;

public sealed class ConfigurationStore
{
    private readonly string _path;

    /// <summary>Full path of the config file this store reads and writes.</summary>
    public string ConfigPath => _path;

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
    public string SidecarUrl { get; set; } = "http://127.0.0.1:4200";
    public int? ActiveProjectId { get; set; }

    /// <summary>Configurable BGM/mood library directory (SoundStage MoodLibrary). Empty = default under DataDir.</summary>
    public string BgmLibraryDir { get; set; } = "";

    /// <summary>Configurable scene-image folder for video export (manual-folder provider). Empty = projects\scene-images.</summary>
    public string SceneImagesDir { get; set; } = "";

    /// <summary>Configurable ffmpeg executable path. Empty = auto-detect on PATH.</summary>
    public string FfmpegPath { get; set; } = "";

    /// <summary>
    /// When true, annotation skips the deterministic attribution-first parser
    /// (M1) and sends every section to the LLM in full (legacy behavior).
    /// Default false = deterministic-first with needs-llm escalation.
    /// </summary>
    public bool UseFullLlmAnnotation { get; set; }

    /// <summary>Image generation provider: "none" (default, stage no-ops), "gemini" or "comfyui".</summary>
    public string ImageProvider { get; set; } = "none";

    /// <summary>Google (Gemini) API key for image generation. Stored DPAPI-protected like the other secrets.</summary>
    public string ImageGoogleApiKey { get; set; } = "";

    /// <summary>ComfyUI base URL for local image generation (e.g. http://127.0.0.1:8188).</summary>
    public string ImageComfyUiUrl { get; set; } = "http://127.0.0.1:8188";

    /// <summary>Optional ComfyUI checkpoint name (empty = provider default).</summary>
    public string ImageComfyUiCheckpoint { get; set; } = "";

    /// <summary>Output folder for generated images. Empty = projects\scene-images.</summary>
    public string ImageOutputDir { get; set; } = "";

    internal static string ProtectSecret(string plaintext)
    {
        var bytes = ProtectedData.Protect(
            System.Text.Encoding.UTF8.GetBytes(plaintext),
            optionalEntropy: null,
            scope: DataProtectionScope.CurrentUser);
        return $"dpapi:{Convert.ToBase64String(bytes)}";
    }

    internal static string UnprotectSecret(string stored)
    {
        if (!stored.StartsWith("dpapi:", StringComparison.Ordinal))
            throw new InvalidOperationException("Not a DPAPI-protected secret.");
        var bytes = ProtectedData.Unprotect(
            Convert.FromBase64String(stored["dpapi:".Length..]),
            optionalEntropy: null,
            scope: DataProtectionScope.CurrentUser);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// Unwraps a stored secret value. DPAPI-protected values are decrypted;
    /// legacy plaintext values are returned as-is. Because every SaveAsync
    /// protects non-empty secrets, a legacy value is re-saved protected on
    /// the next save.
    /// </summary>
    internal static string ReadSecret(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
            return stored ?? "";
        if (stored.StartsWith("dpapi:", StringComparison.Ordinal))
            return UnprotectSecret(stored);
        return stored;
    }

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
                LlmApiKey = ReadSecret(snapshot.LlmApiKey);
            if (snapshot.LlmModel is not null)
                LlmModel = snapshot.LlmModel;
            LlmCliPath = snapshot.LlmCliPath ?? "";
            if (!string.IsNullOrEmpty(snapshot.TtsProvider))
                TtsProvider = snapshot.TtsProvider;
            if (!string.IsNullOrEmpty(snapshot.TtsBaseUrl))
                TtsBaseUrl = snapshot.TtsBaseUrl;
            if (snapshot.TtsApiKey is not null)
                TtsApiKey = ReadSecret(snapshot.TtsApiKey);
            if (!string.IsNullOrEmpty(snapshot.TtsModel))
                TtsModel = snapshot.TtsModel;
            if (!string.IsNullOrEmpty(snapshot.Voice))
                Voice = snapshot.Voice;
            Aliases = snapshot.Aliases ?? new();
            VoiceAssignments = snapshot.VoiceAssignments ?? new();
            AnnotatePromptPath = snapshot.AnnotatePromptPath ?? "";
            ReviewPromptPath = snapshot.ReviewPromptPath ?? "";
            SidecarScriptPath = snapshot.SidecarScriptPath ?? "";
            if (!string.IsNullOrWhiteSpace(snapshot.SidecarUrl))
                SidecarUrl = snapshot.SidecarUrl!;
            ActiveProjectId = snapshot.ActiveProjectId;
            BgmLibraryDir = snapshot.BgmLibraryDir ?? "";
            SceneImagesDir = snapshot.SceneImagesDir ?? "";
            FfmpegPath = snapshot.FfmpegPath ?? "";
            if (snapshot.UseFullLlmAnnotation.HasValue)
                UseFullLlmAnnotation = snapshot.UseFullLlmAnnotation.Value;
            if (!string.IsNullOrEmpty(snapshot.ImageProvider))
                ImageProvider = snapshot.ImageProvider;
            if (snapshot.ImageGoogleApiKey is not null)
                ImageGoogleApiKey = ReadSecret(snapshot.ImageGoogleApiKey);
            if (!string.IsNullOrEmpty(snapshot.ImageComfyUiUrl))
                ImageComfyUiUrl = snapshot.ImageComfyUiUrl;
            ImageComfyUiCheckpoint = snapshot.ImageComfyUiCheckpoint ?? "";
            ImageOutputDir = snapshot.ImageOutputDir ?? "";
        }
        catch (Exception ex)
        {
            // Keep defaults but do not let the next Save silently destroy the file:
            // back it up first so the corrupt content stays recoverable.
            System.Diagnostics.Trace.TraceWarning(
                $"Failed to load configuration from '{_path}': {ex.Message}");
            BackupCorruptFile();
        }
    }

    private void BackupCorruptFile()
    {
        try
        {
            var bakPath = _path + ".bak";
            File.Copy(_path, bakPath, overwrite: true);
            System.Diagnostics.Trace.TraceWarning($"Backed up unreadable config to '{bakPath}'.");
        }
        catch (Exception backupEx)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"Failed to back up config '{_path}': {backupEx.Message}");
        }
    }

    public Task SaveAsync()
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // The set of top-level property names the snapshot serializes. Anything
        // else in the file is an unknown field owned by a sibling/future version
        // and must be carried forward instead of dropped.
        var knownFields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in typeof(ConfigurationSnapshot).GetProperties()
                     .Select(p => p.Name)
                     .Where(n => n != nameof(ConfigurationSnapshot.Extra)))
            knownFields.Add(name);

        var snapshot = new ConfigurationSnapshot
        {
            LlmProvider = LlmProvider,
            LlmBaseUrl = LlmBaseUrl,
            LlmApiKey = string.IsNullOrEmpty(LlmApiKey) ? LlmApiKey : ProtectSecret(LlmApiKey),
            LlmModel = LlmModel,
            LlmCliPath = LlmCliPath,
            TtsProvider = TtsProvider,
            TtsBaseUrl = TtsBaseUrl,
            TtsApiKey = string.IsNullOrEmpty(TtsApiKey) ? TtsApiKey : ProtectSecret(TtsApiKey),
            TtsModel = TtsModel,
            Voice = Voice,
            Aliases = Aliases,
            VoiceAssignments = VoiceAssignments,
            AnnotatePromptPath = AnnotatePromptPath,
            ReviewPromptPath = ReviewPromptPath,
            SidecarScriptPath = SidecarScriptPath,
            SidecarUrl = SidecarUrl,
            ActiveProjectId = ActiveProjectId,
            BgmLibraryDir = BgmLibraryDir,
            SceneImagesDir = SceneImagesDir,
            FfmpegPath = FfmpegPath,
            UseFullLlmAnnotation = UseFullLlmAnnotation,
            ImageProvider = ImageProvider,
            ImageGoogleApiKey = string.IsNullOrEmpty(ImageGoogleApiKey) ? ImageGoogleApiKey : ProtectSecret(ImageGoogleApiKey),
            ImageComfyUiUrl = ImageComfyUiUrl,
            ImageComfyUiCheckpoint = ImageComfyUiCheckpoint,
            ImageOutputDir = ImageOutputDir,
        };
        CarryForwardExtraFields(snapshot, knownFields);

        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
        return File.WriteAllTextAsync(_path, json);
    }

    /// <summary>
    /// Merges unknown/extra top-level JSON fields from the current on-disk file
    /// into the snapshot before save, so fields written by other components or
    /// future versions are preserved. Known properties from the snapshot win;
    /// only unrecognized names are carried over from the previous file.
    /// Best-effort: a failing merge never blocks the save.
    /// </summary>
    private void CarryForwardExtraFields(ConfigurationSnapshot snapshot, HashSet<string> knownFields)
    {
        try
        {
            if (!File.Exists(_path))
                return;
            var json = File.ReadAllText(_path);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            snapshot.Extra ??= new Dictionary<string, JsonElement>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                // Only carry forward fields the snapshot does NOT own. Carrying a
                // known field back would resurrect stale legacy values (e.g. an
                // old plaintext key) that this save just re-protected.
                if (!knownFields.Contains(prop.Name))
                    snapshot.Extra.TryAdd(prop.Name, prop.Value.Clone());
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"Unknown-field preservation skipped for '{_path}': {ex.Message}");
        }
    }

    private sealed class ConfigurationSnapshot
    {
        /// <summary>
        /// Captures every top-level JSON property the store does not recognize
        /// (JsonExtensionData), so unknown/extra fields written by other
        /// components or future versions round-trip on save instead of being
        /// silently dropped.
        /// </summary>
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }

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
        public string? SidecarUrl { get; set; }
        public int? ActiveProjectId { get; set; }
        public string? BgmLibraryDir { get; set; }
        public string? SceneImagesDir { get; set; }
        public string? FfmpegPath { get; set; }
        public bool? UseFullLlmAnnotation { get; set; }
        public string? ImageProvider { get; set; }
        public string? ImageGoogleApiKey { get; set; }
        public string? ImageComfyUiUrl { get; set; }
        public string? ImageComfyUiCheckpoint { get; set; }
        public string? ImageOutputDir { get; set; }
    }
}
