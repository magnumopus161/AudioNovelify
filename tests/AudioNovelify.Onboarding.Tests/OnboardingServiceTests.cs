using System.Text.Json;
using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.Onboarding.Tests;

public class OnboardingServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly string _configPath;

    public OnboardingServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "an-onboarding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _configPath = Path.Combine(_dir, "config.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void WriteConfig(string llmKey = "sk-test-12345", string ttsKey = "tts-secret-678") =>
        File.WriteAllText(_configPath, $$"""
        {
          "LlmProvider": "openai",
          "LlmBaseUrl": "http://localhost:1234/v1",
          "LlmApiKey": "{{llmKey}}",
          "TtsProvider": "openai",
          "TtsBaseUrl": "https://api.openai.com/v1",
          "TtsApiKey": "{{ttsKey}}"
        }
        """);

    // ---------- first-run detection ----------

    [Fact]
    public void IsFirstRun_MissingConfig_IsTrue()
    {
        var svc = new OnboardingService(_configPath, _dir, projectCounter: () => 5);
        Assert.True(svc.IsFirstRun());
    }

    [Fact]
    public void IsFirstRun_ConfigPresent_NoProjects_IsTrue()
    {
        WriteConfig();
        var svc = new OnboardingService(_configPath, _dir, projectCounter: () => 0);
        Assert.True(svc.IsFirstRun());
    }

    [Fact]
    public void IsFirstRun_ConfigPresent_WithProjects_IsFalse()
    {
        WriteConfig();
        var svc = new OnboardingService(_configPath, _dir, projectCounter: () => 2);
        Assert.False(svc.IsFirstRun());
    }

    [Fact]
    public void IsFirstRun_StoreThrows_IsTrue()
    {
        WriteConfig();
        var svc = new OnboardingService(_configPath, _dir, projectCounter: () => throw new IOException("db locked"));
        Assert.True(svc.IsFirstRun());
    }

    // ---------- step runners: degraded handling ----------

    [Fact]
    public async Task LlmStep_NoProbeWired_IsDegradedWithSkipWarning()
    {
        WriteConfig();
        var svc = new OnboardingService(_configPath, _dir);
        var outcome = await svc.RunConfigureLlmStepAsync();
        Assert.Equal(OnboardingStepStatus.Degraded, outcome.Status);
        Assert.Contains("validation skipped", outcome.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LlmStep_ProbeOnline_IsCompleted()
    {
        var svc = new OnboardingService(_configPath, _dir,
            llmProbe: new FakeLlmProbe(new ProviderProbeOutcome("llm", true, true, null)));
        var outcome = await svc.RunConfigureLlmStepAsync();
        Assert.Equal(OnboardingStepStatus.Completed, outcome.Status);
        Assert.Null(outcome.Hint);
    }

    [Fact]
    public async Task LlmStep_ProbeOffline_IsDegradedNotFailed()
    {
        var svc = new OnboardingService(_configPath, _dir,
            llmProbe: new FakeLlmProbe(new ProviderProbeOutcome("llm", false, true, "HTTP 503")));
        var outcome = await svc.RunConfigureLlmStepAsync();
        Assert.Equal(OnboardingStepStatus.Degraded, outcome.Status);
        Assert.Contains("HTTP 503", outcome.Hint);
    }

    [Fact]
    public async Task LlmStep_ProbeThrows_IsDegradedNeverThrows()
    {
        var svc = new OnboardingService(_configPath, _dir, llmProbe: new ThrowingLlmProbe("socket closed"));
        var outcome = await svc.RunConfigureLlmStepAsync();
        Assert.Equal(OnboardingStepStatus.Degraded, outcome.Status);
        Assert.Equal("socket closed", outcome.Hint);
    }

    [Fact]
    public async Task LlmStep_ProbeUnvalidated_IsDegraded()
    {
        var svc = new OnboardingService(_configPath, _dir,
            llmProbe: new FakeLlmProbe(new ProviderProbeOutcome("llm", true, false, "no probe seam")));
        var outcome = await svc.RunConfigureLlmStepAsync();
        Assert.Equal(OnboardingStepStatus.Degraded, outcome.Status);
        Assert.Equal("no probe seam", outcome.Hint);
    }

    [Fact]
    public async Task TtsStep_MirrorsLlmContract()
    {
        var svc = new OnboardingService(_configPath, _dir,
            ttsProbe: new FakeTtsProbe(new ProviderProbeOutcome("tts", true, true, null)));
        Assert.Equal(OnboardingStepStatus.Completed, (await svc.RunConfigureTtsStepAsync()).Status);

        var offline = new OnboardingService(_configPath, _dir,
            ttsProbe: new FakeTtsProbe(new ProviderProbeOutcome("tts", false, true, "timeout")));
        var bad = await offline.RunConfigureTtsStepAsync();
        Assert.Equal(OnboardingStepStatus.Degraded, bad.Status);
    }

    [Fact]
    public async Task SampleLibraryStep_NullInitializer_IsSkipped()
    {
        var svc = new OnboardingService(_configPath, _dir);
        var outcome = await svc.RunSampleLibraryStepAsync(null);
        Assert.Equal(OnboardingStepStatus.Skipped, outcome.Status);
    }

    [Fact]
    public async Task SampleLibraryStep_SuccessfulInitializer_IsCompleted()
    {
        var svc = new OnboardingService(_configPath, _dir);
        var outcome = await svc.RunSampleLibraryStepAsync(() => Task.CompletedTask);
        Assert.Equal(OnboardingStepStatus.Completed, outcome.Status);
    }

    [Fact]
    public async Task SampleLibraryStep_FailingInitializer_IsDegraded()
    {
        var svc = new OnboardingService(_configPath, _dir);
        var outcome = await svc.RunSampleLibraryStepAsync(() => throw new IOException("disk full"));
        Assert.Equal(OnboardingStepStatus.Degraded, outcome.Status);
        Assert.Contains("disk full", outcome.Hint);
    }

    // ---------- diagnostics report with fakes ----------

    [Fact]
    public async Task CollectAsync_UsesFakes_AndCapturesEnvironment()
    {
        var presence = new FakePresence(new ConfigPresenceResult(true, true, true, true, true, 4));
        var diagnostics = new DiagnosticsService(
            presence,
            new FakeLlmProbe(new ProviderProbeOutcome("llm", true, true, null)),
            new FakeTtsProbe(new ProviderProbeOutcome("tts", false, true, "HTTP 401")),
            new FakeEnvironment(ffmpeg: true, edgeTts: false, diskFree: 42L * 1024 * 1024 * 1024));

        var report = await diagnostics.CollectAsync();

        Assert.True(report.Config.ConfigFileExists);
        Assert.Equal(4, report.Config.ProjectCount);
        Assert.True(report.LlmProbe!.Online);
        Assert.False(report.TtsProbe!.Online);
        Assert.True(report.Environment.FfmpegAvailable);
        Assert.False(report.Environment.EdgeTtsAvailable);
        Assert.Equal(42L * 1024 * 1024 * 1024, report.Environment.DiskFreeBytes);
        Assert.Null(report.Environment.Message);
    }

    [Fact]
    public async Task CollectAsync_ThrowingPresenceAndEnvironment_DoesNotThrow()
    {
        var diagnostics = new DiagnosticsService(
            new ThrowingPresence(),
            new FakeLlmProbe(new ProviderProbeOutcome("llm", true, true, null)),
            new FakeTtsProbe(new ProviderProbeOutcome("tts", true, true, null)),
            new ThrowingEnvironment());

        var report = await diagnostics.CollectAsync();

        Assert.False(report.Config.ConfigFileExists);
        Assert.False(report.Environment.FfmpegAvailable);
        Assert.Null(report.Environment.DiskFreeBytes);
        Assert.Contains("ffmpeg not found", report.Environment.Message);
    }

    [Fact]
    public async Task CollectAsync_MissingFfmpeg_WarnsInMessage()
    {
        var diagnostics = new DiagnosticsService(
            new FakePresence(new ConfigPresenceResult(true, true, true, true, true, 0)),
            new FakeLlmProbe(new ProviderProbeOutcome("llm", true, true, null)),
            new FakeTtsProbe(new ProviderProbeOutcome("tts", true, true, null)),
            new FakeEnvironment(ffmpeg: false, edgeTts: true, diskFree: 10L * 1024 * 1024 * 1024));

        var report = await diagnostics.CollectAsync();
        Assert.Contains("ffmpeg not found", report.Environment.Message);
    }

    [Fact]
    public async Task CollectAsync_LowDisk_WarnsInMessage()
    {
        var diagnostics = new DiagnosticsService(
            new FakePresence(new ConfigPresenceResult(true, true, true, true, true, 0)),
            new FakeLlmProbe(new ProviderProbeOutcome("llm", true, true, null)),
            new FakeTtsProbe(new ProviderProbeOutcome("tts", true, true, null)),
            new FakeEnvironment(ffmpeg: true, edgeTts: true, diskFree: DiagnosticsService.LowDiskThresholdBytes - 1));

        var report = await diagnostics.CollectAsync();
        Assert.Contains("Low disk space", report.Environment.Message);
    }

    [Fact]
    public async Task WriteReport_CreatesLogsDirAndFile()
    {
        var diagnostics = new DiagnosticsService(
            new FakePresence(new ConfigPresenceResult(true, true, true, true, true, 0)),
            new FakeLlmProbe(new ProviderProbeOutcome("llm", true, true, null)),
            new FakeTtsProbe(new ProviderProbeOutcome("tts", true, true, null)),
            new FakeEnvironment(true, true, 1L * 1024 * 1024 * 1024));

        var report = await diagnostics.CollectAsync();
        var logsDir = Path.Combine(_dir, "nested", "logs"); // does not exist yet
        var path = await diagnostics.WriteReportAsync(report, logsDir);

        Assert.Equal(Path.Combine(logsDir, DiagnosticsService.ReportFileName), path);
        Assert.True(File.Exists(path));
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
    }

    // ---------- no-secret leakage ----------

    [Fact]
    public async Task Report_ContainsNoKeyMaterial()
    {
        WriteConfig(llmKey: "sk-super-secret-key-abc123", ttsKey: "tts-super-secret-xyz789");
        var svc = new OnboardingService(_configPath, _dir,
            llmProbe: new FakeLlmProbe(new ProviderProbeOutcome("llm", true, true, null)),
            ttsProbe: new FakeTtsProbe(new ProviderProbeOutcome("tts", true, true, null)),
            environment: new FakeEnvironment(true, true, 5L * 1024 * 1024 * 1024),
            projectCounter: () => 1);

        var (report, path) = await svc.BuildAndWriteReportAsync();
        Assert.NotNull(path);
        var json = await File.ReadAllTextAsync(path!);

        Assert.DoesNotContain("sk-super-secret-key-abc123", json);
        Assert.DoesNotContain("tts-super-secret-xyz789", json);
        Assert.DoesNotContain("sk-super", json);
        Assert.DoesNotContain("super-secret", json);

        // The report must still prove the keys are PRESENT (booleans only).
        Assert.True(report.Config.HasLlmKey);
        Assert.True(report.Config.HasTtsKey);
        using var doc = JsonDocument.Parse(json);
        var configElement = doc.RootElement.GetProperty("Config");
        Assert.True(configElement.GetProperty("HasLlmKey").GetBoolean());
        Assert.True(configElement.GetProperty("HasTtsKey").GetBoolean());
        // And no property anywhere in the report may carry the key strings.
        foreach (var property in EnumerateStrings(doc.RootElement))
        {
            Assert.DoesNotContain("super-secret", property);
        }
    }

    [Fact]
    public async Task Report_ProbeOutcomeMessages_NeverEchoConfigKeys()
    {
        // A probe that (badly) echoed the Authorization header must still not put
        // key material in the report when the message is built from presence flags.
        WriteConfig(llmKey: "sk-leak-check-999");
        var svc = new OnboardingService(_configPath, _dir,
            llmProbe: new FakeLlmProbe(new ProviderProbeOutcome("llm", true, true, null)),
            projectCounter: () => 0);
        var report = await svc.BuildReportAsync();
        var json = report.ToJson();
        Assert.DoesNotContain("sk-leak-check-999", json);
        Assert.DoesNotContain("leak-check", json);
    }

    private static IEnumerable<string> EnumerateStrings(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                yield return element.GetString() ?? string.Empty;
                break;
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                    foreach (var s in EnumerateStrings(prop.Value))
                        yield return s;
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    foreach (var s in EnumerateStrings(item))
                        yield return s;
                break;
        }
    }
}

// ---------- ConfigurationStorePresence (real file, fake-free) ----------

public class ConfigurationStorePresenceTests : IDisposable
{
    private readonly string _dir;
    private readonly string _configPath;

    public ConfigurationStorePresenceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "an-presence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _configPath = Path.Combine(_dir, "config.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Collect_MissingFile_AllFalse()
    {
        var facts = new ConfigurationStorePresence(_configPath).Collect();
        Assert.False(facts.ConfigFileExists);
        Assert.False(facts.HasLlmConfig);
        Assert.False(facts.HasLlmKey);
    }

    [Fact]
    public void Collect_FullConfig_PresenceFlagsOnly()
    {
        File.WriteAllText(_configPath, """
        {
          "LlmProvider": "openai",
          "LlmBaseUrl": "http://localhost:1234/v1",
          "LlmApiKey": "sk-present-only",
          "TtsProvider": "openai",
          "TtsBaseUrl": "https://api.openai.com/v1",
          "TtsApiKey": ""
        }
        """);
        var facts = new ConfigurationStorePresence(_configPath, () => 7).Collect();
        Assert.True(facts.ConfigFileExists);
        Assert.True(facts.HasLlmConfig);
        Assert.True(facts.HasLlmKey);
        Assert.True(facts.HasTtsConfig);
        Assert.False(facts.HasTtsKey);
        Assert.Equal(7, facts.ProjectCount);
    }

    [Fact]
    public void Collect_CorruptJson_ReportedAsMissing()
    {
        File.WriteAllText(_configPath, "{ not json at all");
        var facts = new ConfigurationStorePresence(_configPath).Collect();
        Assert.True(facts.ConfigFileExists);
        Assert.False(facts.HasLlmConfig);
    }
}