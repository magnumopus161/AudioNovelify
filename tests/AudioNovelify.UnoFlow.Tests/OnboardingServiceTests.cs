using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.UnoFlow.Tests;

/// <summary>
/// OnboardingService state-machine flows: first-run detection, step skip, and
/// no-secret leakage through the diagnostics report. All file IO uses temp dirs;
/// probes are fakes or the shipped skip-validation fallbacks.
/// </summary>
public class OnboardingServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"an_onb_{Guid.NewGuid():N}");

    public OnboardingServiceTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    private string WriteConfig(string extraJson = "")
    {
        var path = Path.Combine(_tempDir, "config.json");
        var json = $$"""
        {
          "LlmProvider": "openai",
          "LlmBaseUrl": "https://api.example.test",
          "LlmApiKey": "sk-secret-VALUE-should-never-leak",
          "TtsProvider": "openai",
          "TtsBaseUrl": "https://api.example.test",
          "TtsApiKey": "sk-tts-secret-VALUE"
          {{extraJson}}
        }
        """;
        File.WriteAllText(path, json);
        return path;
    }

    // ---- First-run detection ------------------------------------------------------

    [Fact]
    public void IsFirstRun_MissingConfig_True()
    {
        var svc = new OnboardingService(
            configPath: Path.Combine(_tempDir, "nope", "config.json"),
            dataDir: _tempDir,
            projectCounter: () => 5);
        Assert.True(svc.IsFirstRun());
    }

    [Fact]
    public void IsFirstRun_ConfigPresentButNoProjects_True()
    {
        var config = WriteConfig();
        var svc = new OnboardingService(configPath: config, dataDir: _tempDir, projectCounter: () => 0);
        Assert.True(svc.IsFirstRun());
    }

    [Fact]
    public void IsFirstRun_ConfigPresentWithProjects_False()
    {
        var config = WriteConfig();
        var svc = new OnboardingService(configPath: config, dataDir: _tempDir, projectCounter: () => 3);
        Assert.False(svc.IsFirstRun());
    }

    [Fact]
    public void IsFirstRun_ProjectCounterThrows_TreatedAsFirstRun()
    {
        var config = WriteConfig();
        var svc = new OnboardingService(configPath: config, dataDir: _tempDir,
            projectCounter: () => throw new InvalidOperationException("store broken"));
        Assert.True(svc.IsFirstRun());
    }

    // ---- State machine: order, skip, degrade, idempotency -------------------------

    [Fact]
    public void Machine_StepsAdvanceInWizardOrder()
    {
        var machine = new OnboardingStateMachine();
        Assert.Equal(OnboardingStep.ConfigureLlm, machine.CurrentStep);

        machine.Advance(OnboardingStep.ConfigureLlm, OnboardingStepStatus.Completed);
        Assert.Equal(OnboardingStep.ConfigureTts, machine.CurrentStep);

        machine.Advance(OnboardingStep.ConfigureTts, OnboardingStepStatus.Skipped);
        Assert.Equal(OnboardingStep.InitSampleLibrary, machine.CurrentStep);

        machine.Skip(OnboardingStep.InitSampleLibrary);
        Assert.Equal(OnboardingStep.CreateFirstProject, machine.CurrentStep);

        machine.Advance(OnboardingStep.CreateFirstProject, OnboardingStepStatus.Completed);
        Assert.Equal(OnboardingStep.Done, machine.CurrentStep);
        Assert.True(machine.Snapshot().IsFinished);
    }

    [Fact]
    public void Machine_SkipRecordsSkippedStatusWithDefaultHint()
    {
        var machine = new OnboardingStateMachine();
        machine.Skip(OnboardingStep.ConfigureLlm);

        var outcome = machine.Snapshot().OutcomeFor(OnboardingStep.ConfigureLlm);
        Assert.NotNull(outcome);
        Assert.Equal(OnboardingStepStatus.Skipped, outcome!.Status);
        Assert.Equal("Skipped by user.", outcome.Hint);
        Assert.False(outcome.IsBlocking); // a skip never blocks the flow
    }

    [Fact]
    public void Machine_DegradedStep_NeverBlocksAndAdvances()
    {
        var machine = new OnboardingStateMachine();
        machine.MarkDegraded(OnboardingStep.ConfigureLlm, "probe timed out");

        var outcome = machine.Snapshot().OutcomeFor(OnboardingStep.ConfigureLlm)!;
        Assert.Equal(OnboardingStepStatus.Degraded, outcome.Status);
        Assert.False(outcome.IsBlocking);
        Assert.Equal(OnboardingStep.ConfigureTts, machine.CurrentStep);
    }

    [Fact]
    public void Machine_ReRunningAStep_ReplacesItsOutcome()
    {
        var machine = new OnboardingStateMachine();
        machine.Advance(OnboardingStep.ConfigureLlm, OnboardingStepStatus.Degraded, "first try failed");
        machine.Advance(OnboardingStep.ConfigureLlm, OnboardingStepStatus.Completed);

        Assert.Single(machine.Outcomes, o => o.Step == OnboardingStep.ConfigureLlm);
        Assert.Equal(OnboardingStepStatus.Completed,
            machine.Snapshot().OutcomeFor(OnboardingStep.ConfigureLlm)!.Status);
    }

    [Fact]
    public void Machine_AdvancingDone_Throws()
    {
        var machine = new OnboardingStateMachine();
        Assert.Throws<ArgumentException>(() =>
            machine.Advance(OnboardingStep.Done, OnboardingStepStatus.Completed));
    }

    [Fact]
    public void Checklist_BuildsFourRowsInStepOrder_PendingDefaultsFilled()
    {
        var machine = new OnboardingStateMachine();
        var rows = OnboardingChecklist.Build(machine.Snapshot());

        // Four actionable rows (ConfigureLlm..CreateFirstProject); Done is not a row.
        Assert.Equal(4, rows.Count);
        Assert.Equal(OnboardingStep.ConfigureLlm, rows[0].Step);
        Assert.Equal(OnboardingStep.CreateFirstProject, rows[^1].Step);
        Assert.All(rows.Take(3), r => Assert.True(r.IsOptional));
        Assert.False(rows[^1].IsOptional);
        Assert.All(rows, r => Assert.False(string.IsNullOrWhiteSpace(r.Hint)));
        Assert.All(rows, r => Assert.Equal(OnboardingStepStatus.Pending, r.Status));
    }

    // ---- Service step runners: degraded provider passes with warning ---------------

    [Fact]
    public async Task RunConfigureLlmStep_NoProbeWired_DegradedNotFailed()
    {
        var svc = new OnboardingService(configPath: WriteConfig(), dataDir: _tempDir);

        var outcome = await svc.RunConfigureLlmStepAsync();

        Assert.Equal(OnboardingStep.ConfigureLlm, outcome.Step);
        Assert.Equal(OnboardingStepStatus.Degraded, outcome.Status);
        Assert.NotNull(outcome.Hint); // "validation skipped" style warning
        Assert.False(outcome.IsBlocking);
    }

    [Fact]
    public async Task RunConfigureTtsStep_OfflineProbe_DegradedWithReason()
    {
        var svc = new OnboardingService(
            configPath: WriteConfig(),
            dataDir: _tempDir,
            ttsProbe: new FixedTtsProbe(new ProviderProbeOutcome("edge-tts", Online: false, Validated: true, "connection refused")));

        var outcome = await svc.RunConfigureTtsStepAsync();

        Assert.Equal(OnboardingStepStatus.Degraded, outcome.Status);
        Assert.Equal("connection refused", outcome.Hint);
    }

    [Fact]
    public async Task RunConfigureLlmStep_OnlineValidatedProbe_Completed()
    {
        var svc = new OnboardingService(
            configPath: WriteConfig(),
            dataDir: _tempDir,
            llmProbe: new FixedLlmProbe(new ProviderProbeOutcome("openai", Online: true, Validated: true, null)));

        var outcome = await svc.RunConfigureLlmStepAsync();

        Assert.Equal(OnboardingStepStatus.Completed, outcome.Status);
        Assert.Null(outcome.Hint);
    }

    [Fact]
    public async Task RunSampleLibraryStep_NullInitializer_Skipped()
    {
        var svc = new OnboardingService(configPath: WriteConfig(), dataDir: _tempDir);
        var outcome = await svc.RunSampleLibraryStepAsync(initializer: null);
        Assert.Equal(OnboardingStepStatus.Skipped, outcome.Status);
    }

    [Fact]
    public async Task RunSampleLibraryStep_FailingInitializer_DegradedNotFailed()
    {
        var svc = new OnboardingService(configPath: WriteConfig(), dataDir: _tempDir);
        var outcome = await svc.RunSampleLibraryStepAsync(() =>
            Task.FromException(new InvalidOperationException("library corrupt")));
        Assert.Equal(OnboardingStepStatus.Degraded, outcome.Status);
        Assert.Contains("library corrupt", outcome.Hint);
    }

    // ---- No-secret leakage ---------------------------------------------------------

    [Fact]
    public async Task BuildReport_WithSecretsInConfig_ReportContainsNoKeyMaterial()
    {
        var config = WriteConfig();
        var svc = new OnboardingService(configPath: config, dataDir: _tempDir);

        var report = await svc.BuildReportAsync();
        var json = report.ToJson();

        // Presence flags are reported; values are not.
        Assert.True(report.Config.HasLlmKey);
        Assert.True(report.Config.HasTtsKey);
        Assert.DoesNotContain("sk-secret-VALUE-should-never-leak", json);
        Assert.DoesNotContain("sk-tts-secret-VALUE", json);
        Assert.DoesNotContain("ApiKey", json); // the key PROPERTY NAME never appears either
    }

    [Fact]
    public async Task BuildAndWriteReport_WritesReportFileWithoutSecrets()
    {
        var config = WriteConfig();
        var svc = new OnboardingService(configPath: config, dataDir: _tempDir);

        var (report, reportPath) = await svc.BuildAndWriteReportAsync();

        Assert.NotNull(reportPath);
        Assert.True(File.Exists(reportPath!));
        var written = await File.ReadAllTextAsync(reportPath!);
        Assert.DoesNotContain("sk-secret-VALUE-should-never-leak", written);
        Assert.Contains("\"HasLlmKey\": true", written);
    }

    [Fact]
    public void Presence_FreshInstall_NoConfigReportsAllFalse()
    {
        var presence = new ConfigurationStorePresence(Path.Combine(_tempDir, "missing.json"), () => 7);
        var facts = presence.Collect();

        Assert.False(facts.ConfigFileExists);
        Assert.False(facts.HasLlmKey);
        Assert.False(facts.HasTtsKey);
        Assert.Equal(7, facts.ProjectCount);
    }

    // ---- Fakes ---------------------------------------------------------------------

    private sealed class FixedLlmProbe(ProviderProbeOutcome outcome) : ILlmProbe
    {
        public Task<ProviderProbeOutcome> ProbeAsync(CancellationToken ct = default) => Task.FromResult(outcome);
    }

    private sealed class FixedTtsProbe(ProviderProbeOutcome outcome) : ITtsProbe
    {
        public Task<ProviderProbeOutcome> ProbeAsync(CancellationToken ct = default) => Task.FromResult(outcome);
    }
}