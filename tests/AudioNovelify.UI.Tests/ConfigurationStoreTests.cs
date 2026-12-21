using System.Text.Json;
using AudioNovelify.UI;
using Xunit;

namespace AudioNovelify.UI.Tests;

public class ConfigurationStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly string _configPath;

    public ConfigurationStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "AudioNovelify.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _configPath = Path.Combine(_dir, "config.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task SaveAsync_ProtectsSecretsWithDpapi_RoundTrips()
    {
        var store = new ConfigurationStore(_configPath);
        store.TtsApiKey = "sk-secret-tts";
        store.LlmApiKey = "sk-secret-llm";
        await store.SaveAsync();

        // The raw file must not contain the plaintext keys.
        var raw = await File.ReadAllTextAsync(_configPath);
        Assert.DoesNotContain("sk-secret-tts", raw);
        Assert.DoesNotContain("sk-secret-llm", raw);

        // A fresh store reloads the same values via DPAPI unwrap.
        var reloaded = new ConfigurationStore(_configPath);
        Assert.Equal("sk-secret-tts", reloaded.TtsApiKey);
        Assert.Equal("sk-secret-llm", reloaded.LlmApiKey);
    }

    [Fact]
    public async Task SaveAsync_PersistedValuesStartWithDpapiPrefix()
    {
        var store = new ConfigurationStore(_configPath);
        store.TtsApiKey = "abc123";
        await store.SaveAsync();

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(_configPath));
        var stored = doc.RootElement.GetProperty("TtsApiKey").GetString();
        Assert.NotNull(stored);
        Assert.StartsWith("dpapi:", stored);
    }

    [Fact]
    public async Task Load_LegacyPlaintextKeys_AreReadAndResavedProtected()
    {
        // Simulate a legacy config file written by an older version (plaintext keys).
        await File.WriteAllTextAsync(_configPath, """
        {
          "LlmProvider": "openai",
          "LlmBaseUrl": "http://localhost:1234/v1",
          "LlmApiKey": "legacy-llm-key",
          "LlmModel": "qwen",
          "TtsApiKey": "legacy-tts-key",
          "Voice": "coral"
        }
        """);

        var store = new ConfigurationStore(_configPath);
        Assert.Equal("legacy-llm-key", store.LlmApiKey);
        Assert.Equal("legacy-tts-key", store.TtsApiKey);

        // Next save must protect the legacy values.
        await store.SaveAsync();
        var raw = await File.ReadAllTextAsync(_configPath);
        Assert.DoesNotContain("legacy-llm-key", raw);
        Assert.DoesNotContain("legacy-tts-key", raw);

        var reloaded = new ConfigurationStore(_configPath);
        Assert.Equal("legacy-llm-key", reloaded.LlmApiKey);
        Assert.Equal("legacy-tts-key", reloaded.TtsApiKey);
    }

    [Fact]
    public void Load_CorruptConfig_IsBackedUpBeforeNextSave()
    {
        var corrupt = "{ this is not valid json ]][";
        File.WriteAllText(_configPath, corrupt);

        var store = new ConfigurationStore(_configPath);
        // Load failed -> defaults kept, corrupt file backed up.
        Assert.Equal("openai", store.LlmProvider);
        var bakPath = _configPath + ".bak";
        Assert.True(File.Exists(bakPath), "Corrupt config should be backed up to config.json.bak");
        Assert.Equal(corrupt, File.ReadAllText(bakPath));
    }

    [Fact]
    public async Task Load_CorruptConfig_ThenSave_KeepsBackupIntact()
    {
        File.WriteAllText(_configPath, "not json at all");

        var store = new ConfigurationStore(_configPath);
        store.Voice = "shimmer";
        await store.SaveAsync();

        // New valid config written, old content preserved in .bak.
        var raw = await File.ReadAllTextAsync(_configPath);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal("shimmer", doc.RootElement.GetProperty("Voice").GetString());
        Assert.Equal("not json at all", File.ReadAllText(_configPath + ".bak"));
    }

    [Fact]
    public async Task SidecarUrl_RoundTrips_WithDefault()
    {
        var store = new ConfigurationStore(_configPath);
        Assert.Equal("http://127.0.0.1:4200", store.SidecarUrl);

        store.SidecarUrl = "http://192.168.1.50:4200";
        await store.SaveAsync();

        var reloaded = new ConfigurationStore(_configPath);
        Assert.Equal("http://192.168.1.50:4200", reloaded.SidecarUrl);
    }

    [Fact]
    public void Load_MissingFile_KeepsDefaults()
    {
        var store = new ConfigurationStore(Path.Combine(_dir, "does_not_exist.json"));
        Assert.Equal("openai", store.LlmProvider);
        Assert.Equal("", store.TtsApiKey);
        Assert.False(File.Exists(_configPath));
    }

    // ---------- Image generation configuration (ImageStudio wiring, M2) ----------

    [Fact]
    public void Load_MissingFile_ImageDefaultsAreDisabled()
    {
        var store = new ConfigurationStore(Path.Combine(_dir, "missing2.json"));
        Assert.Equal("none", store.ImageProvider);
        Assert.Equal("", store.ImageGoogleApiKey);
        Assert.Equal("http://127.0.0.1:8188", store.ImageComfyUiUrl);
        Assert.Equal("", store.ImageComfyUiCheckpoint);
        Assert.Equal("", store.ImageOutputDir);
    }

    [Fact]
    public async Task ImageConfig_RoundTrips_WithDpapiProtectedKey()
    {
        var store = new ConfigurationStore(_configPath);
        store.ImageProvider = "gemini";
        store.ImageGoogleApiKey = "sk-image-secret";
        store.ImageComfyUiUrl = "http://10.0.0.5:8188";
        store.ImageComfyUiCheckpoint = "anythingV5.safetensors";
        store.ImageOutputDir = Path.Combine(_dir, "out");
        await store.SaveAsync();

        var raw = await File.ReadAllTextAsync(_configPath);
        Assert.DoesNotContain("sk-image-secret", raw);

        var reloaded = new ConfigurationStore(_configPath);
        Assert.Equal("gemini", reloaded.ImageProvider);
        Assert.Equal("sk-image-secret", reloaded.ImageGoogleApiKey);
        Assert.Equal("http://10.0.0.5:8188", reloaded.ImageComfyUiUrl);
        Assert.Equal("anythingV5.safetensors", reloaded.ImageComfyUiCheckpoint);
        Assert.Equal(Path.Combine(_dir, "out"), reloaded.ImageOutputDir);
    }

    [Fact]
    public async Task ImageConfig_LegacyPlaintextKey_IsResavedProtected()
    {
        await File.WriteAllTextAsync(_configPath, """
        {
          "LlmProvider": "openai",
          "ImageProvider": "gemini",
          "ImageGoogleApiKey": "legacy-plain-image-key"
        }
        """);

        var store = new ConfigurationStore(_configPath);
        Assert.Equal("legacy-plain-image-key", store.ImageGoogleApiKey);

        await store.SaveAsync();
        var raw = await File.ReadAllTextAsync(_configPath);
        Assert.DoesNotContain("legacy-plain-image-key", raw);

        var reloaded = new ConfigurationStore(_configPath);
        Assert.Equal("legacy-plain-image-key", reloaded.ImageGoogleApiKey);
    }

    [Fact]
    public async Task ImageConfig_EmptyKey_IsStoredAsEmpty_NotDpapi()
    {
        var store = new ConfigurationStore(_configPath);
        store.ImageProvider = "comfyui";
        await store.SaveAsync();

        using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(_configPath));
        var stored = doc.RootElement.GetProperty("ImageGoogleApiKey").GetString();
        Assert.Equal("", stored);
    }
}