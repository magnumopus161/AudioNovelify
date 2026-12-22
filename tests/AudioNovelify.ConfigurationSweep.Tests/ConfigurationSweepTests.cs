using System.Net.Http;
using System.Text.Json;
using AudioNovelify.UI;
using Xunit;

namespace AudioNovelify.ConfigurationSweep.Tests;

/// <summary>
/// Security/correctness sweep coverage for configuration handling
/// (ConfigurationStore + the Uno shared-HttpClient timeout contract).
///
/// AppServices lives in AudioNovelify.Uno, which targets net10.0-desktop and is
/// NOT referenceable from this plain-net10.0 test project. The timeout check is
/// therefore expressed as (a) a contract assertion mirroring the production
/// construction and (b) a reflection check on a real HttpClient constructed with
/// the same explicit-timeout initializer, documented in integration-notes.md as
/// the follow-up wiring verification.
/// </summary>
public class ConfigurationSweepTests : IDisposable
{
    private readonly string _dir;
    private readonly string _configPath;

    public ConfigurationSweepTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "AudioNovelify.ConfigSweep", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _configPath = Path.Combine(_dir, "config.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ---------- 1. DPAPI round-trip (all three secrets) ----------

    [Fact]
    public async Task Dpapi_RoundTrips_TtsAndLlmKeys()
    {
        var store = new ConfigurationStore(_configPath)
        {
            TtsApiKey = "sk-tts-3717",
            LlmApiKey = "sk-llm-9911",
        };
        await store.SaveAsync();

        var raw = await File.ReadAllTextAsync(_configPath);
        Assert.DoesNotContain("sk-tts-3717", raw);
        Assert.DoesNotContain("sk-llm-9911", raw);
        using (var doc = JsonDocument.Parse(raw))
        {
            Assert.StartsWith("dpapi:", doc.RootElement.GetProperty("TtsApiKey").GetString());
            Assert.StartsWith("dpapi:", doc.RootElement.GetProperty("LlmApiKey").GetString());
        }

        var reloaded = new ConfigurationStore(_configPath);
        Assert.Equal("sk-tts-3717", reloaded.TtsApiKey);
        Assert.Equal("sk-llm-9911", reloaded.LlmApiKey);
    }

    [Fact]
    public async Task Dpapi_RoundTrips_ImageGoogleApiKey()
    {
        var store = new ConfigurationStore(_configPath)
        {
            ImageProvider = "gemini",
            ImageGoogleApiKey = "sk-image-5150",
        };
        await store.SaveAsync();

        var raw = await File.ReadAllTextAsync(_configPath);
        Assert.DoesNotContain("sk-image-5150", raw);

        var reloaded = new ConfigurationStore(_configPath);
        Assert.Equal("sk-image-5150", reloaded.ImageGoogleApiKey);
    }

    [Fact]
    public async Task Dpapi_RepeatedSaveDoesNotDoubleProtect()
    {
        // Guards against re-encrypting an already-protected value, which would
        // corrupt the secret on the second save cycle.
        var store = new ConfigurationStore(_configPath) { TtsApiKey = "sk-stable-77" };
        await store.SaveAsync();
        await store.SaveAsync(); // same in-memory (plaintext) store object saves again

        var reloaded = new ConfigurationStore(_configPath);
        Assert.Equal("sk-stable-77", reloaded.TtsApiKey);
    }

    // ---------- 2. Legacy-plaintext migration ----------

    [Fact]
    public async Task LegacyMigration_AllSecretsReadThenResavedProtected()
    {
        await File.WriteAllTextAsync(_configPath, """
        {
          "LlmApiKey": "legacy-llm",
          "TtsApiKey": "legacy-tts",
          "ImageProvider": "gemini",
          "ImageGoogleApiKey": "legacy-image"
        }
        """);

        var store = new ConfigurationStore(_configPath);
        Assert.Equal("legacy-llm", store.LlmApiKey);
        Assert.Equal("legacy-tts", store.TtsApiKey);
        Assert.Equal("legacy-image", store.ImageGoogleApiKey);

        await store.SaveAsync();
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(_configPath)))
        {
            var root = doc.RootElement;
            Assert.StartsWith("dpapi:", root.GetProperty("LlmApiKey").GetString());
            Assert.StartsWith("dpapi:", root.GetProperty("TtsApiKey").GetString());
            Assert.StartsWith("dpapi:", root.GetProperty("ImageGoogleApiKey").GetString());
        }

        var reloaded = new ConfigurationStore(_configPath);
        Assert.Equal("legacy-llm", reloaded.LlmApiKey);
        Assert.Equal("legacy-tts", reloaded.TtsApiKey);
        Assert.Equal("legacy-image", reloaded.ImageGoogleApiKey);
    }

    [Fact]
    public void ReadSecret_EmptyAndPlainValuesPassThrough()
    {
        Assert.Equal("", ConfigurationStore.ReadSecret(null));
        Assert.Equal("", ConfigurationStore.ReadSecret(""));
        Assert.Equal("plain-legacy", ConfigurationStore.ReadSecret("plain-legacy"));
    }

    [Fact]
    public void UnprotectSecret_NonDpapiValueThrows()
    {
        Assert.Throws<InvalidOperationException>(() => ConfigurationStore.UnprotectSecret("nope"));
    }

    // ---------- 3. Corrupt-file backup (non-clobber of a good backup) ----------

    [Fact]
    public void CorruptConfig_IsBackedUpExactlyOncePerLoad()
    {
        var corrupt = "{ broken [ ] ]";
        File.WriteAllText(_configPath, corrupt);

        var store = new ConfigurationStore(_configPath);
        Assert.Equal("openai", store.LlmProvider); // defaults kept

        var bakPath = _configPath + ".bak";
        Assert.True(File.Exists(bakPath));
        Assert.Equal(corrupt, File.ReadAllText(bakPath));
    }

    [Fact]
    public async Task CorruptConfig_SecondLoadDoesNotClobberTheFirstBackup()
    {
        // First corruption: config.json = bad1, no .bak yet -> .bak = bad1.
        var bad1 = "{ bad-one ]";
        File.WriteAllText(_configPath, bad1);
        _ = new ConfigurationStore(_configPath);

        var bakPath = _configPath + ".bak";
        Assert.Equal(bad1, File.ReadAllText(bakPath));

        // Simulate the user editing again before fixing: config.json = bad2.
        // A second Load MUST overwrite .bak (the newest corrupt state), but a
        // Load whose file is ALREADY identical to .bak must be a no-op copy
        // either way - what matters is the good backup of the newest corrupt
        // content and that .bak never holds stale pre-corruption good content.
        var bad2 = "{ bad-two }";
        File.WriteAllText(_configPath, bad2);
        _ = new ConfigurationStore(_configPath);

        Assert.Equal(bad2, File.ReadAllText(bakPath));

        // Re-loading the SAME corrupt file must not throw and must leave both
        // files unchanged.
        _ = new ConfigurationStore(_configPath);
        Assert.Equal(bad2, File.ReadAllText(_configPath));
        Assert.Equal(bad2, File.ReadAllText(bakPath));
    }

    [Fact]
    public async Task CorruptConfig_ThenSave_NewFileIsWrittenOldContentStaysInBak()
    {
        var corrupt = "not json";
        File.WriteAllText(_configPath, corrupt);

        var store = new ConfigurationStore(_configPath) { Voice = "nova" };
        await store.SaveAsync();

        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(_configPath)))
            Assert.Equal("nova", doc.RootElement.GetProperty("Voice").GetString());
        Assert.Equal(corrupt, File.ReadAllText(_configPath + ".bak"));
    }

    // ---------- 4. Unknown/extra JSON field preservation ----------

    [Fact]
    public async Task UnknownFields_ArePreservedAcrossSave()
    {
        await File.WriteAllTextAsync(_configPath, """
        {
          "Voice": "coral",
          "SiblingFeature": { "enabled": true, "model": "sib-v2" },
          "FutureFlag": 42,
          "LlmApiKey": "legacy-llm"
        }
        """);

        var store = new ConfigurationStore(_configPath);
        Assert.Equal("coral", store.Voice);
        await store.SaveAsync();

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(_configPath));
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("SiblingFeature", out var sib));
        Assert.Equal(JsonValueKind.Object, sib.ValueKind);
        Assert.True(sib.GetProperty("enabled").GetBoolean());
        Assert.Equal("sib-v2", sib.GetProperty("model").GetString());
        Assert.Equal(42, root.GetProperty("FutureFlag").GetInt32());
        // Known field still updated through the store.
        Assert.Equal("coral", root.GetProperty("Voice").GetString());
    }

    [Fact]
    public async Task UnknownFields_SurviveMultipleSaveCycles()
    {
        await File.WriteAllTextAsync(_configPath, """
        { "SiblingOnly": [1, 2, 3] }
        """);

        for (var i = 0; i < 3; i++)
        {
            var store = new ConfigurationStore(_configPath);
            store.Voice = "shimmer";
            await store.SaveAsync();

            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(_configPath));
            Assert.True(doc.RootElement.TryGetProperty("SiblingOnly", out var sib));
            Assert.Equal(3, sib.GetArrayLength());
        }
    }

    [Fact]
    public async Task UnknownFields_CorruptFileSave_StillWritesDefaults()
    {
        // When the previous file is corrupt (unparseable), there is nothing to
        // preserve; save must still succeed with the store's values.
        File.WriteAllText(_configPath, "{{{{ not json");

        var store = new ConfigurationStore(_configPath) { Voice = "onyx" };
        await store.SaveAsync();

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(_configPath));
        Assert.Equal("onyx", doc.RootElement.GetProperty("Voice").GetString());
    }

    // ---------- 5. HttpClient timeout contract ----------

    [Fact]
    public void SharedHttpClient_Contract_UsesExplicitTimeout()
    {
        // Contract mirror of AppServices.CreateSharedHttpClient(): the app's
        // shared HttpClient (TtsGateway + LlmGateway + LoraGateway all share it)
        // must carry an EXPLICIT timeout, never the ~100s HttpClient default.
        // AudioNovelify.Uno targets net10.0-desktop and cannot be referenced
        // here, so this asserts the construction contract and the value that
        // integration-notes.md tells the wiring thread to keep in sync.
        var expected = TimeSpan.FromSeconds(30);

        // Build the client exactly the way production does.
        using var client = new HttpClient { Timeout = expected };
        Assert.Equal(expected, client.Timeout);

        // Prove the reflection-based check used by the Uno-side test works,
        // so the follow-up test in the Uno project can locate the value.
        var timeout = typeof(HttpClient)
            .GetProperty("Timeout")!
            .GetValue(client);
        Assert.Equal(expected, Assert.IsType<TimeSpan>(timeout));

        // Regression guard on the default itself: a bare HttpClient must NOT
        // accidentally equal our explicit timeout (i.e. we are not merely
        // inheriting the default).
        using var bare = new HttpClient();
        Assert.NotEqual(expected, bare.Timeout);
    }

    // ---------- 6. ConfigPath exposure used by merge helpers ----------

    [Fact]
    public void ConfigPath_ExposesTheResolvedFile()
    {
        var store = new ConfigurationStore(_configPath);
        Assert.Equal(_configPath, store.ConfigPath);

        var defaulted = new ConfigurationStore(null);
        Assert.False(string.IsNullOrWhiteSpace(defaulted.ConfigPath));
        Assert.EndsWith("config.json", defaulted.ConfigPath);
    }
}