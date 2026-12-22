using System.Text.Json;
using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.Onboarding.Tests;

// ---------- fakes ----------

internal sealed class FakeLlmProbe(ProviderProbeOutcome outcome) : ILlmProbe
{
    public int Calls { get; private set; }
    public Task<ProviderProbeOutcome> ProbeAsync(CancellationToken ct = default)
    {
        Calls++;
        return Task.FromResult(outcome);
    }
}

internal sealed class ThrowingLlmProbe(string message) : ILlmProbe
{
    public Task<ProviderProbeOutcome> ProbeAsync(CancellationToken ct = default) =>
        throw new InvalidOperationException(message);
}

internal sealed class FakeTtsProbe(ProviderProbeOutcome outcome) : ITtsProbe
{
    public Task<ProviderProbeOutcome> ProbeAsync(CancellationToken ct = default) =>
        Task.FromResult(outcome);
}

internal sealed class FakeEnvironment(
    bool ffmpeg, bool edgeTts, long? diskFree) : IOnboardingEnvironment
{
    public bool FfmpegAvailable => ffmpeg;
    public bool EdgeTtsAvailable => edgeTts;
    public long? FreeDiskBytes(string directoryPath) => diskFree;
}

internal sealed class ThrowingEnvironment : IOnboardingEnvironment
{
    public bool FfmpegAvailable => throw new IOException("no path");
    public bool EdgeTtsAvailable => throw new IOException("no path");
    public long? FreeDiskBytes(string directoryPath) => throw new IOException("no drive");
}

internal sealed class FakePresence(ConfigPresenceResult result) : IOnboardingConfigPresence
{
    public ConfigPresenceResult Collect() => result;
}

internal sealed class ThrowingPresence : IOnboardingConfigPresence
{
    public ConfigPresenceResult Collect() => throw new InvalidOperationException("store down");
}

// ---------- state machine ----------

public class StateMachineTests
{
    [Fact]
    public void Fresh_Machine_StartsAtLlmStep()
    {
        var sm = new OnboardingStateMachine();
        Assert.Equal(OnboardingStep.ConfigureLlm, sm.CurrentStep);
        Assert.Empty(sm.Outcomes);
        Assert.False(sm.Snapshot().IsFinished);
    }

    [Fact]
    public void Advance_WalksAllFiveStepsInOrder()
    {
        var sm = new OnboardingStateMachine();
        sm.Advance(OnboardingStep.ConfigureLlm, OnboardingStepStatus.Completed);
        Assert.Equal(OnboardingStep.ConfigureTts, sm.CurrentStep);
        sm.Advance(OnboardingStep.ConfigureTts, OnboardingStepStatus.Completed);
        Assert.Equal(OnboardingStep.InitSampleLibrary, sm.CurrentStep);
        sm.Advance(OnboardingStep.InitSampleLibrary, OnboardingStepStatus.Skipped);
        Assert.Equal(OnboardingStep.CreateFirstProject, sm.CurrentStep);
        sm.Advance(OnboardingStep.CreateFirstProject, OnboardingStepStatus.Completed);
        Assert.Equal(OnboardingStep.Done, sm.CurrentStep);
        Assert.True(sm.Snapshot().IsFinished);
    }

    [Fact]
    public void Advance_AnyStatus_NeverBlocks()
    {
        foreach (var status in new[]
                 {
                     OnboardingStepStatus.Completed,
                     OnboardingStepStatus.Skipped,
                     OnboardingStepStatus.Degraded,
                     OnboardingStepStatus.Failed,
                 })
        {
            var sm = new OnboardingStateMachine();
            sm.Advance(OnboardingStep.ConfigureLlm, status, "hint");
            sm.Advance(OnboardingStep.ConfigureTts, status, "hint");
            sm.Advance(OnboardingStep.InitSampleLibrary, status, "hint");
            sm.Advance(OnboardingStep.CreateFirstProject, status, "hint");
            Assert.Equal(OnboardingStep.Done, sm.CurrentStep);
            Assert.True(sm.Snapshot().IsFinished);
        }
    }

    [Fact]
    public void MarkDegraded_RecordsHint_AndAdvances()
    {
        var sm = new OnboardingStateMachine();
        var snapshot = sm.MarkDegraded(OnboardingStep.ConfigureLlm, "provider offline");
        var outcome = snapshot.OutcomeFor(OnboardingStep.ConfigureLlm);
        Assert.NotNull(outcome);
        Assert.Equal(OnboardingStepStatus.Degraded, outcome!.Status);
        Assert.Equal("provider offline", outcome.Hint);
        Assert.Equal(OnboardingStep.ConfigureTts, sm.CurrentStep);
    }

    [Fact]
    public void Skip_RecordsSkippedWithDefaultHint_AndAdvances()
    {
        var sm = new OnboardingStateMachine();
        sm.Skip(OnboardingStep.InitSampleLibrary);
        var outcome = sm.Snapshot().OutcomeFor(OnboardingStep.InitSampleLibrary);
        Assert.Equal(OnboardingStepStatus.Skipped, outcome!.Status);
        Assert.Equal("Skipped by user.", outcome.Hint);
        Assert.Equal(OnboardingStep.CreateFirstProject, sm.CurrentStep);
    }

    [Fact]
    public void RerunningAStep_ReplacesItsOutcome()
    {
        var sm = new OnboardingStateMachine();
        sm.Advance(OnboardingStep.ConfigureLlm, OnboardingStepStatus.Degraded, "offline");
        sm.Advance(OnboardingStep.ConfigureLlm, OnboardingStepStatus.Completed);
        Assert.Single(sm.Outcomes);
        Assert.Equal(OnboardingStepStatus.Completed, sm.Outcomes[0].Status);
    }

    [Fact]
    public void Advance_Done_Throws()
    {
        var sm = new OnboardingStateMachine();
        Assert.Throws<ArgumentException>(() => sm.Advance(OnboardingStep.Done, OnboardingStepStatus.Completed));
    }
}

// ---------- checklist builders ----------

public class ChecklistTests
{
    [Fact]
    public void Build_ReturnsFourRowsInStepOrder()
    {
        var sm = new OnboardingStateMachine();
        var rows = OnboardingChecklist.Build(sm.Snapshot());
        Assert.Equal(4, rows.Count);
        Assert.Equal(
            new[]
            {
                OnboardingStep.ConfigureLlm,
                OnboardingStep.ConfigureTts,
                OnboardingStep.InitSampleLibrary,
                OnboardingStep.CreateFirstProject,
            },
            rows.Select(r => r.Step).ToArray());
    }

    [Fact]
    public void Build_UsesOutcomeStatusAndHint_WhenRecorded()
    {
        var sm = new OnboardingStateMachine();
        sm.Advance(OnboardingStep.ConfigureLlm, OnboardingStepStatus.Degraded, "probe failed");
        var rows = OnboardingChecklist.Build(sm.Snapshot());
        Assert.Equal(OnboardingStepStatus.Degraded, rows[0].Status);
        Assert.Equal("probe failed", rows[0].Hint);
    }

    [Fact]
    public void Build_DefaultsPendingWithDefaultHint_WhenNoOutcome()
    {
        var rows = OnboardingChecklist.Build(new OnboardingStateMachine().Snapshot());
        Assert.All(rows, r =>
        {
            Assert.Equal(OnboardingStepStatus.Pending, r.Status);
            Assert.Equal(ChecklistSnapshot.DefaultHint(r.Step), r.Hint);
        });
    }

    [Fact]
    public void Build_MarksOptionalSteps()
    {
        var rows = OnboardingChecklist.Build(new OnboardingStateMachine().Snapshot());
        Assert.True(rows[0].IsOptional); // LLM
        Assert.True(rows[1].IsOptional); // TTS
        Assert.True(rows[2].IsOptional); // sample library
        Assert.False(rows[3].IsOptional); // first project
    }

    [Fact]
    public void HintFromReport_MentionsProbeFailure()
    {
        var report = new OnboardingReport(
            DateTimeOffset.UtcNow,
            new ConfigPresenceResult(true, true, true, true, true, 3),
            new ProviderProbeOutcome("llm", Online: false, Validated: true, Message: "HTTP 401"),
            new ProviderProbeOutcome("tts", Online: true, Validated: true, null),
            new EnvironmentProbeResult(true, true, 10L * 1024 * 1024 * 1024, null));

        var hint = OnboardingChecklist.HintFromReport(OnboardingStep.ConfigureLlm, report);
        Assert.Contains("HTTP 401", hint);
    }

    [Fact]
    public void HintFromReport_MentionsLowDisk()
    {
        var report = new OnboardingReport(
            DateTimeOffset.UtcNow,
            new ConfigPresenceResult(true, true, true, true, true, 3),
            null,
            null,
            new EnvironmentProbeResult(true, true, 100L * 1024 * 1024, null));

        var hint = OnboardingChecklist.HintFromReport(OnboardingStep.ConfigureTts, report);
        Assert.Contains("Low disk space", hint);
    }

    [Fact]
    public void HintFromReport_MentionsMissingConfig()
    {
        var report = new OnboardingReport(
            DateTimeOffset.UtcNow,
            new ConfigPresenceResult(false, false, false, false, false, 0),
            null,
            null,
            new EnvironmentProbeResult(true, true, null, null));

        var hint = OnboardingChecklist.HintFromReport(OnboardingStep.ConfigureLlm, report);
        Assert.Contains("No config.json", hint);
    }

    [Fact]
    public void HintFromReport_HealthyFallsBackToDefaultHint()
    {
        var report = new OnboardingReport(
            DateTimeOffset.UtcNow,
            new ConfigPresenceResult(true, true, true, true, true, 3),
            new ProviderProbeOutcome("llm", Online: true, Validated: true, null),
            new ProviderProbeOutcome("tts", Online: true, Validated: true, null),
            new EnvironmentProbeResult(true, true, 50L * 1024 * 1024 * 1024, null));

        Assert.Equal(
            ChecklistSnapshot.DefaultHint(OnboardingStep.ConfigureLlm),
            OnboardingChecklist.HintFromReport(OnboardingStep.ConfigureLlm, report));
    }
}