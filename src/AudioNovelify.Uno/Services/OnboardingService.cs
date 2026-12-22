using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioNovelify.Uno.Services;

/// <summary>
/// The five first-run steps, in the order the wizard presents them. Step 3
/// (sample library) is optional; every other step can be skipped by the user
/// and never blocks the flow.
/// </summary>
public enum OnboardingStep
{
    ConfigureLlm = 1,
    ConfigureTts = 2,
    InitSampleLibrary = 3,
    CreateFirstProject = 4,
    Done = 5,
}

/// <summary>Per-step status in the onboarding state machine.</summary>
public enum OnboardingStepStatus
{
    /// <summary>Not yet attempted.</summary>
    Pending,

    /// <summary>Step completed successfully.</summary>
    Completed,

    /// <summary>Step was skipped by the user (or has no actionable work).</summary>
    Skipped,

    /// <summary>Step ran but a probe/validation failed; the user may continue anyway.</summary>
    Degraded,

    /// <summary>Step raised an exception; recorded and the flow moved on.</summary>
    Failed,
}

/// <summary>
/// Immutable snapshot of one onboarding step, rendered by the wizard UI:
/// which step, where it stands, and a hint the UI can show.
/// </summary>
/// <param name="Step">The onboarding step this row describes.</param>
/// <param name="Status">Current status of the step.</param>
/// <param name="Hint">Human-readable guidance or failure/skip reason; null when none.</param>
/// <param name="IsOptional">True when the user may skip this step without losing functionality.</param>
public sealed record ChecklistSnapshot(
    OnboardingStep Step,
    OnboardingStepStatus Status,
    string? Hint,
    bool IsOptional)
{
    /// <summary>Steps that may be skipped without blocking onboarding.</summary>
    public static IReadOnlyList<OnboardingStep> OptionalSteps { get; } =
        [OnboardingStep.ConfigureLlm, OnboardingStep.ConfigureTts, OnboardingStep.InitSampleLibrary];

    /// <summary>Default hint text for a step that has not run yet.</summary>
    public static string DefaultHint(OnboardingStep step) => step switch
    {
        OnboardingStep.ConfigureLlm => "Pick your LLM provider and run a tiny probe call.",
        OnboardingStep.ConfigureTts => "Pick a text-to-speech provider and run a tiny probe call.",
        OnboardingStep.InitSampleLibrary => "Optional: generate the synthetic BGM/ambience sample library.",
        OnboardingStep.CreateFirstProject => "Create your first project from a template (or a blank one).",
        OnboardingStep.Done => "You're all set. Happy narrating!",
        _ => string.Empty,
    };
}

/// <summary>One step's outcome inside an <see cref="OnboardingStateSnapshot"/>.</summary>
/// <param name="Step">Step identifier.</param>
/// <param name="Status">Where the step stands.</param>
/// <param name="Hint">Reason text for skipped/degraded/failed steps; null otherwise.</param>
public sealed record OnboardingStepOutcome(
    OnboardingStep Step,
    OnboardingStepStatus Status,
    string? Hint)
{
    /// <summary>Whether this outcome lets onboarding proceed past the step.</summary>
    public bool IsBlocking => Status is OnboardingStepStatus.Failed or OnboardingStepStatus.Degraded
        ? false // never blocks
        : Status == OnboardingStepStatus.Pending;
}

/// <summary>
/// Full state of a first-run session: which step is current and every step's
/// outcome so far. Immutable; produced by <see cref="IOnboardingStateMachine"/>.
/// </summary>
/// <param name="CurrentStep">Step the user should see next (or Done once finished).</param>
/// <param name="Outcomes">Outcome per step, in step order; missing steps default to Pending.</param>
public sealed record OnboardingStateSnapshot(
    OnboardingStep CurrentStep,
    IReadOnlyList<OnboardingStepOutcome> Outcomes)
{
    /// <summary>True when every actionable step has been completed, skipped, degraded or failed (flow is over).</summary>
    public bool IsFinished => Outcomes.Count >= 4 && Outcomes.All(o => o.Status != OnboardingStepStatus.Pending);

    /// <summary>Look up one step's outcome; null when the step has no recorded outcome.</summary>
    public OnboardingStepOutcome? OutcomeFor(OnboardingStep step) =>
        Outcomes.FirstOrDefault(o => o.Step == step);
}

/// <summary>
/// Pure, deterministic onboarding state machine. Advancing never blocks on a
/// single failing step: Degraded/Failed outcomes still move the flow forward.
/// </summary>
public sealed class OnboardingStateMachine
{
    private readonly List<OnboardingStepOutcome> _outcomes = [];

    /// <summary>Outcomes recorded so far (copy).</summary>
    public IReadOnlyList<OnboardingStepOutcome> Outcomes => _outcomes.AsReadOnly();

    /// <summary>The step the user should see next.</summary>
    public OnboardingStep CurrentStep =>
        _outcomes.Count == 0
            ? OnboardingStep.ConfigureLlm
            : _outcomes[^1].Step switch
            {
                OnboardingStep.ConfigureLlm => OnboardingStep.ConfigureTts,
                OnboardingStep.ConfigureTts => OnboardingStep.InitSampleLibrary,
                OnboardingStep.InitSampleLibrary => OnboardingStep.CreateFirstProject,
                OnboardingStep.CreateFirstProject => OnboardingStep.Done,
                _ => OnboardingStep.Done,
            };

    /// <summary>Takes an immutable snapshot of the current state.</summary>
    public OnboardingStateSnapshot Snapshot() => new(CurrentStep, Outcomes);

    /// <summary>
    /// Records the outcome of <paramref name="step"/> and advances to the next step.
    /// Any status (Completed, Skipped, Degraded, Failed) advances the flow.
    /// </summary>
    public OnboardingStateSnapshot Advance(OnboardingStep step, OnboardingStepStatus status, string? hint = null)
    {
        if (step == OnboardingStep.Done)
            throw new ArgumentException("Done is not an actionable step.", nameof(step));

        _outcomes.RemoveAll(o => o.Step == step); // idempotent: re-running a step replaces its outcome
        _outcomes.Add(new OnboardingStepOutcome(step, status, hint));
        return Snapshot();
    }

    /// <summary>
    /// Records a skipped step (hint defaults to a skip notice) and advances.
    /// Optional steps are the only ones the UI offers a skip button for; the machine
    /// does not enforce that, the wizard UI decides which skips it shows.
    /// </summary>
    public OnboardingStateSnapshot Skip(OnboardingStep step, string? hint = null) =>
        Advance(step, OnboardingStepStatus.Skipped, hint ?? "Skipped by user.");

    /// <summary>
    /// Marks a step degraded with the given hint and advances: the failing step never
    /// blocks onboarding, it just records why it is not healthy.
    /// </summary>
    public OnboardingStateSnapshot MarkDegraded(OnboardingStep step, string hint) =>
        Advance(step, OnboardingStepStatus.Degraded, hint);
}

/// <summary>
/// One probe's verdict: whether the provider answered, plus a sanitized message.
/// Mirrors Gateway's <see cref="ProviderHealthResult"/> but stays onboarding-owned
/// so the diagnostics layer never copies provider key material into a report.
/// </summary>
/// <param name="ProviderName">Display name of the probed provider (never a key).</param>
/// <param name="Online">Whether the probe succeeded.</param>
/// <param name="Validated">False when validation was skipped (no health seam available).</param>
/// <param name="Message">Sanitized outcome text; null when healthy.</param>
public sealed record ProviderProbeOutcome(
    string ProviderName,
    bool Online,
    bool Validated,
    string? Message);

/// <summary>
/// Seam for validating an LLM provider with a tiny probe call. The wiring layer
/// plugs <see cref="ProviderHealth"/> in; when nothing is wired the onboarding
/// service skips validation with a warning instead of failing.
/// </summary>
public interface ILlmProbe
{
    /// <summary>Probes the configured LLM provider. Must not throw.</summary>
    Task<ProviderProbeOutcome> ProbeAsync(CancellationToken ct = default);
}

/// <summary>
/// Seam for validating the TTS provider. Same contract as <see cref="ILlmProbe"/>.
/// </summary>
public interface ITtsProbe
{
    /// <summary>Probes the configured TTS provider. Must not throw.</summary>
    Task<ProviderProbeOutcome> ProbeAsync(CancellationToken ct = default);
}

/// <summary>Fallback LLM probe used when no health seam is wired: skips validation with a warning.</summary>
public sealed class SkipValidationLlmProbe(string providerName) : ILlmProbe
{
    /// <inheritdoc />
    public Task<ProviderProbeOutcome> ProbeAsync(CancellationToken ct = default) =>
        Task.FromResult(new ProviderProbeOutcome(providerName, Online: true, Validated: false,
            Message: "No LLM health probe available; validation skipped."));
}

/// <summary>Fallback TTS probe used when no health seam is wired: skips validation with a warning.</summary>
public sealed class SkipValidationTtsProbe(string providerName) : ITtsProbe
{
    /// <inheritdoc />
    public Task<ProviderProbeOutcome> ProbeAsync(CancellationToken ct = default) =>
        Task.FromResult(new ProviderProbeOutcome(providerName, Online: true, Validated: false,
            Message: "No TTS health probe available; validation skipped."));
}

/// <summary>Environment probe results collected into the diagnostics report.</summary>
/// <param name="FfmpegAvailable">Whether ffmpeg resolves on PATH (or via configured path).</param>
/// <param name="EdgeTtsAvailable">Whether edge-tts resolves on PATH.</param>
/// <param name="DiskFreeBytes">Free disk space under the data directory; null when undeterminable.</param>
/// <param name="Message">Human-readable note about any of the above.</param>
public sealed record EnvironmentProbeResult(
    bool FfmpegAvailable,
    bool EdgeTtsAvailable,
    long? DiskFreeBytes,
    string? Message);

/// <summary>Config-presence summary: which config knobs are set, never their values.</summary>
/// <param name="ConfigFileExists">Whether config.json exists on disk.</param>
/// <param name="HasLlmConfig">True when an LLM provider + base URL are configured.</param>
/// <param name="HasLlmKey">True when an LLM API key is present (presence only, value never recorded).</param>
/// <param name="HasTtsConfig">True when a TTS provider + base URL are configured.</param>
/// <param name="HasTtsKey">True when a TTS API key is present (presence only, value never recorded).</param>
/// <param name="ProjectCount">Number of projects in the store (0 on a fresh install or store failure).</param>
public sealed record ConfigPresenceResult(
    bool ConfigFileExists,
    bool HasLlmConfig,
    bool HasLlmKey,
    bool HasTtsConfig,
    bool HasTtsKey,
    int ProjectCount);

/// <summary>
/// Diagnostics bundle written to the logs dir at the end of onboarding steps 1-3:
/// config presence (never secret values), provider health results, ffmpeg/edge-tts
/// availability, and disk free space. Used to build step hints and to attach to
/// bug reports.
/// </summary>
/// <param name="GeneratedAtUtc">When the report was produced.</param>
/// <param name="Config">Config-presence summary.</param>
/// <param name="LlmProbe">LLM provider probe outcome (may be unvalidated).</param>
/// <param name="TtsProbe">TTS provider probe outcome (may be unvalidated).</param>
/// <param name="Environment">ffmpeg / edge-tts / disk facts.</param>
public sealed record OnboardingReport(
    DateTimeOffset GeneratedAtUtc,
    ConfigPresenceResult Config,
    ProviderProbeOutcome? LlmProbe,
    ProviderProbeOutcome? TtsProbe,
    EnvironmentProbeResult Environment)
{
    /// <summary>Serialized JSON of the report (the shape written to the logs dir).</summary>
    public string ToJson() => JsonSerializer.Serialize(this, OnboardingJson.Options);
}

/// <summary>Shared JSON options for onboarding persistence.</summary>
internal static class OnboardingJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>
/// Pure builders for the pieces the wizard UI renders. No I/O, no seams:
/// tests construct these directly and the UI consumes the output unchanged.
/// </summary>
public static class OnboardingChecklist
{
    /// <summary>
    /// Builds the full five-row checklist from a state snapshot. Rows are always
    /// returned in step order; rows without a recorded outcome default to Pending
    /// with the default hint.
    /// </summary>
    public static IReadOnlyList<ChecklistSnapshot> Build(OnboardingStateSnapshot state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return Enum.GetValues<OnboardingStep>()
            .Where(s => s != OnboardingStep.Done)
            .Select(s =>
            {
                var outcome = state.OutcomeFor(s);
                var status = outcome?.Status ?? OnboardingStepStatus.Pending;
                var hint = outcome?.Hint ?? ChecklistSnapshot.DefaultHint(s);
                return new ChecklistSnapshot(s, status, hint, ChecklistSnapshot.OptionalSteps.Contains(s));
            })
            .ToList();
    }

    /// <summary>
    /// Builds a hint line for a step from the diagnostics report (used for steps
    /// 1-3): mentions skipped validation, probe failure, or low disk space.
    /// Never includes key material.
    /// </summary>
    public static string HintFromReport(OnboardingStep step, OnboardingReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var parts = new List<string>();

        if (!report.Config.ConfigFileExists)
            parts.Add("No config.json found yet.");
        else if (!report.Config.HasLlmConfig)
            parts.Add("LLM provider not configured.");
        else if (!report.Config.HasTtsConfig)
            parts.Add("TTS provider not configured.");

        var probe = step switch
        {
            OnboardingStep.ConfigureLlm => report.LlmProbe,
            OnboardingStep.ConfigureTts => report.TtsProbe,
            _ => null,
        };
        if (probe is not null && !probe.Online)
            parts.Add($"Probe failed: {probe.Message}");
        else if (probe is { Validated: false })
            parts.Add(probe.Message ?? "Validation skipped.");

        if (report.Environment.DiskFreeBytes is long free && free < DiagnosticsService.LowDiskThresholdBytes)
            parts.Add($"Low disk space: {free / (1024 * 1024)} MB free.");

        return parts.Count == 0
            ? ChecklistSnapshot.DefaultHint(step)
            : string.Join(" ", parts);
    }
}

/// <summary>
/// Environment seam for the diagnostics bundle: ffmpeg/edge-tts availability and
/// disk free space. Production implementation resolves PATH; tests inject fakes.
/// </summary>
public interface IOnboardingEnvironment
{
    /// <summary>Whether ffmpeg is reachable (PATH).</summary>
    bool FfmpegAvailable { get; }

    /// <summary>Whether the edge-tts CLI is reachable on PATH.</summary>
    bool EdgeTtsAvailable { get; }

    /// <summary>Free disk bytes under the given directory; null when undeterminable.</summary>
    long? FreeDiskBytes(string directoryPath);
}

/// <summary>Config-presence seam: the wizard's config store answers this without exposing secrets.</summary>
public interface IOnboardingConfigPresence
{
    /// <summary>Collects presence facts (never values) for the current config.</summary>
    ConfigPresenceResult Collect();
}

/// <summary>Default environment probe: PATH lookup for ffmpeg/edge-tts, drive free-space query.</summary>
public sealed class DefaultOnboardingEnvironment : IOnboardingEnvironment
{
    /// <inheritdoc />
    public bool FfmpegAvailable => ResolveOnPath("ffmpeg") || ResolveOnPath("ffmpeg.exe");

    /// <inheritdoc />
    public bool EdgeTtsAvailable => ResolveOnPath("edge-tts") || ResolveOnPath("edge-tts.exe");

    /// <inheritdoc />
    public long? FreeDiskBytes(string directoryPath)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directoryPath));
            if (string.IsNullOrEmpty(root))
                return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool ResolveOnPath(string toolName)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return pathVar.Split(Path.PathSeparator)
            .Where(dir => !string.IsNullOrWhiteSpace(dir))
            .Any(dir =>
            {
                try { return File.Exists(Path.Combine(dir, toolName)); }
                catch { return false; }
            });
    }
}

/// <summary>
/// Collects the diagnostics bundle and writes it to the logs dir as
/// onboarding-report.json. The report contains config PRESENCE flags and
/// probe verdicts only; no API key or secret value ever reaches it (enforced by
/// the record shapes and by tests).
/// </summary>
public sealed class DiagnosticsService
{
    /// <summary>Free disk below this threshold earns a warning hint (~500 MB).</summary>
    public const long LowDiskThresholdBytes = 500L * 1024 * 1024;

    /// <summary>Report file name written under the logs directory.</summary>
    public const string ReportFileName = "onboarding-report.json";

    private readonly IOnboardingConfigPresence _presence;
    private readonly ILlmProbe _llmProbe;
    private readonly ITtsProbe _ttsProbe;
    private readonly IOnboardingEnvironment _environment;

    public DiagnosticsService(
        IOnboardingConfigPresence presence,
        ILlmProbe llmProbe,
        ITtsProbe ttsProbe,
        IOnboardingEnvironment environment)
    {
        _presence = presence ?? throw new ArgumentNullException(nameof(presence));
        _llmProbe = llmProbe ?? throw new ArgumentNullException(nameof(llmProbe));
        _ttsProbe = ttsProbe ?? throw new ArgumentNullException(nameof(ttsProbe));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
    }

    /// <summary>
    /// Runs every probe and builds the report. Probe exceptions are captured as
    /// offline verdicts: a failing probe never throws out of diagnostics.
    /// </summary>
    public async Task<OnboardingReport> CollectAsync(CancellationToken ct = default)
    {
        var config = SafeCollect();
        var llm = await SafeLlmProbeAsync().ConfigureAwait(false);
        var tts = await SafeTtsProbeAsync().ConfigureAwait(false);

        var ffmpeg = SafeBool(() => _environment.FfmpegAvailable);
        var edgeTts = SafeBool(() => _environment.EdgeTtsAvailable);
        long? disk = null;
        try
        {
            disk = _environment.FreeDiskBytes(".");
        }
        catch
        {
            disk = null;
        }

        var message = !ffmpeg
            ? "ffmpeg not found on PATH; audio mixing will be unavailable."
            : disk is long free && free < LowDiskThresholdBytes
                ? $"Low disk space ({free / (1024 * 1024)} MB free)."
                : null;

        return new OnboardingReport(
            DateTimeOffset.UtcNow,
            config,
            llm,
            tts,
            new EnvironmentProbeResult(ffmpeg, edgeTts, disk, message));
    }

    /// <summary>
    /// Writes ReportFileName under logsDir and returns the path. Creates the
    /// directory when missing; IO failures surface to the caller (the wizard
    /// decides how to present them, the onboarding flow never blocks on them).
    /// </summary>
    public async Task<string> WriteReportAsync(OnboardingReport report, string logsDir, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDir);

        Directory.CreateDirectory(logsDir);
        var path = Path.Combine(logsDir, ReportFileName);
        await File.WriteAllTextAsync(path, report.ToJson(), ct).ConfigureAwait(false);
        return path;
    }

    private ConfigPresenceResult SafeCollect()
    {
        try { return _presence.Collect(); }
        catch
        {
            return new ConfigPresenceResult(false, false, false, false, false, 0);
        }
    }

    private async Task<ProviderProbeOutcome> SafeLlmProbeAsync()
    {
        try { return await _llmProbe.ProbeAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ProviderProbeOutcome("llm", Online: false, Validated: true, Message: ex.Message);
        }
    }

    private async Task<ProviderProbeOutcome> SafeTtsProbeAsync()
    {
        try { return await _ttsProbe.ProbeAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ProviderProbeOutcome("tts", Online: false, Validated: true, Message: ex.Message);
        }
    }

    private static bool SafeBool(Func<bool> action)
    {
        try { return action(); }
        catch { return false; }
    }
}

/// <summary>
/// Production diagnostics seam backed by the UI layer's ConfigurationStore.
/// Reports PRESENCE of config knobs and keys only; key values are never read
/// into the report, only their emptiness is checked.
/// </summary>
/// <param name="configPath">Path to config.json (null = default user location).</param>
/// <param name="projects">Optional project count provider; null reports 0 projects.</param>
public sealed class ConfigurationStorePresence(
    string? configPath = null,
    Func<int>? projectCounter = null) : IOnboardingConfigPresence
{
    /// <inheritdoc />
    public ConfigPresenceResult Collect()
    {
        var path = configPath
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AudioNovelify", "config.json");

        var exists = File.Exists(path);
        if (!exists)
            return new ConfigPresenceResult(false, false, false, false, false, projectCounter?.Invoke() ?? 0);

        string? llmProvider = null, llmBaseUrl = null, llmKey = null, ttsProvider = null, ttsBaseUrl = null, ttsKey = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            llmProvider = ReadString(root, "LlmProvider");
            llmBaseUrl = ReadString(root, "LlmBaseUrl");
            llmKey = ReadString(root, "LlmApiKey");
            ttsProvider = ReadString(root, "TtsProvider");
            ttsBaseUrl = ReadString(root, "TtsBaseUrl");
            ttsKey = ReadString(root, "TtsApiKey");
        }
        catch
        {
            // Unreadable config: report as missing rather than throwing out of diagnostics.
            return new ConfigPresenceResult(true, false, false, false, false, projectCounter?.Invoke() ?? 0);
        }

        return new ConfigPresenceResult(
            ConfigFileExists: true,
            HasLlmConfig: !string.IsNullOrWhiteSpace(llmProvider) && !string.IsNullOrWhiteSpace(llmBaseUrl),
            HasLlmKey: !string.IsNullOrWhiteSpace(llmKey),
            HasTtsConfig: !string.IsNullOrWhiteSpace(ttsProvider) && !string.IsNullOrWhiteSpace(ttsBaseUrl),
            HasTtsKey: !string.IsNullOrWhiteSpace(ttsKey),
            ProjectCount: projectCounter?.Invoke() ?? 0);
    }

    private static string? ReadString(JsonElement root, string propertyName) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(propertyName, out var prop)
        && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}

/// <summary>
/// Orchestrates the first-run flow for the future wizard UI: detects whether this
/// is a first run, walks the five steps, never blocks on a single failing step
/// (a failing or unprobeable step is marked degraded and the flow continues), and
/// writes a diagnostics report to the logs dir.
/// </summary>
/// <param name="configPath">Path to config.json (null = default user location).</param>
/// <param name="dataDir">Data directory used for the disk-free probe and logs dir.</param>
/// <param name="llmProbe">LLM validation seam; null skips validation with a warning.</param>
/// <param name="ttsProbe">TTS validation seam; null skips validation with a warning.</param>
/// <param name="environment">Environment probe seam; defaults to PATH/drive resolution.</param>
/// <param name="projectCounter">Project count provider (first-run detection + step 4 skip logic).</param>
public sealed class OnboardingService
{
    private readonly string? _configPath;
    private readonly string _dataDir;
    private readonly ILlmProbe? _llmProbe;
    private readonly ITtsProbe? _ttsProbe;
    private readonly IOnboardingEnvironment _environment;
    private readonly Func<int>? _projectCounter;

    public OnboardingService(
        string? configPath = null,
        string? dataDir = null,
        ILlmProbe? llmProbe = null,
        ITtsProbe? ttsProbe = null,
        IOnboardingEnvironment? environment = null,
        Func<int>? projectCounter = null)
    {
        _configPath = configPath;
        _dataDir = dataDir ?? ".";
        _llmProbe = llmProbe;
        _ttsProbe = ttsProbe;
        _environment = environment ?? new DefaultOnboardingEnvironment();
        _projectCounter = projectCounter;
    }

    /// <summary>Logs directory used for the diagnostics report.</summary>
    public string LogsDir => Path.Combine(_dataDir, "logs");

    /// <summary>
    /// Detects first run: true when config.json is missing OR the project store
    /// is empty (no projects).
    /// </summary>
    public bool IsFirstRun()
    {
        var path = ResolveConfigPath();
        if (!File.Exists(path))
            return true;

        try
        {
            return (_projectCounter?.Invoke() ?? 0) == 0;
        }
        catch
        {
            // Store unreadable: treat as first run so the wizard still offers setup.
            return true;
        }
    }

    /// <summary>
    /// Builds the diagnostics bundle for steps 1-3 without writing it. Probe
    /// seams that are null skip validation with a warning (degraded, not failed).
    /// </summary>
    public async Task<OnboardingReport> BuildReportAsync(CancellationToken ct = default)
    {
        var presence = new ConfigurationStorePresence(_configPath, _projectCounter);
        var llmProbe = _llmProbe ?? new SkipValidationLlmProbe(LlmProviderName());
        var ttsProbe = _ttsProbe ?? new SkipValidationTtsProbe(TtsProviderName());
        var diagnostics = new DiagnosticsService(presence, llmProbe, ttsProbe, _environment);
        return await diagnostics.CollectAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds and writes the diagnostics report under the logs dir. Returns the
    /// report plus the written path; IO failures return the report with a null path.
    /// </summary>
    public async Task<(OnboardingReport Report, string? ReportPath)> BuildAndWriteReportAsync(CancellationToken ct = default)
    {
        var report = await BuildReportAsync(ct).ConfigureAwait(false);
        try
        {
            var presence = new ConfigurationStorePresence(_configPath, _projectCounter);
            var diagnostics = new DiagnosticsService(
                presence,
                _llmProbe ?? new SkipValidationLlmProbe(LlmProviderName()),
                _ttsProbe ?? new SkipValidationTtsProbe(TtsProviderName()),
                _environment);
            var path = await diagnostics.WriteReportAsync(report, LogsDir, ct).ConfigureAwait(false);
            return (report, path);
        }
        catch
        {
            // Diagnostics must never break onboarding: report still returned, no path.
            return (report, null);
        }
    }

    /// <summary>
    /// Runs step 1 (configure LLM): validates with the wired probe, or skips
    /// validation with a warning when no probe seam exists. Returns the outcome
    /// the wizard should record; never throws.
    /// </summary>
    public async Task<OnboardingStepOutcome> RunConfigureLlmStepAsync(CancellationToken ct = default)
    {
        var probe = _llmProbe ?? new SkipValidationLlmProbe(LlmProviderName());
        try
        {
            var result = await probe.ProbeAsync(ct).ConfigureAwait(false);
            if (!result.Validated)
                return new OnboardingStepOutcome(OnboardingStep.ConfigureLlm, OnboardingStepStatus.Degraded, result.Message);
            return result.Online
                ? new OnboardingStepOutcome(OnboardingStep.ConfigureLlm, OnboardingStepStatus.Completed, null)
                : new OnboardingStepOutcome(OnboardingStep.ConfigureLlm, OnboardingStepStatus.Degraded, result.Message ?? "Provider unreachable.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new OnboardingStepOutcome(OnboardingStep.ConfigureLlm, OnboardingStepStatus.Degraded, ex.Message);
        }
    }

    /// <summary>
    /// Runs step 2 (configure TTS): same contract as <see cref="RunConfigureLlmStepAsync"/>.
    /// </summary>
    public async Task<OnboardingStepOutcome> RunConfigureTtsStepAsync(CancellationToken ct = default)
    {
        var probe = _ttsProbe ?? new SkipValidationTtsProbe(TtsProviderName());
        try
        {
            var result = await probe.ProbeAsync(ct).ConfigureAwait(false);
            if (!result.Validated)
                return new OnboardingStepOutcome(OnboardingStep.ConfigureTts, OnboardingStepStatus.Degraded, result.Message);
            return result.Online
                ? new OnboardingStepOutcome(OnboardingStep.ConfigureTts, OnboardingStepStatus.Completed, null)
                : new OnboardingStepOutcome(OnboardingStep.ConfigureTts, OnboardingStepStatus.Degraded, result.Message ?? "Provider unreachable.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new OnboardingStepOutcome(OnboardingStep.ConfigureTts, OnboardingStepStatus.Degraded, ex.Message);
        }
    }

    /// <summary>
    /// Runs step 3 (optional sample-library init) through the injected initializer.
    /// A failing initializer is degraded, never fatal.
    /// </summary>
    public async Task<OnboardingStepOutcome> RunSampleLibraryStepAsync(
        Func<Task>? initializer,
        CancellationToken ct = default)
    {
        if (initializer is null)
            return new OnboardingStepOutcome(OnboardingStep.InitSampleLibrary, OnboardingStepStatus.Skipped, "No sample library initializer wired; skipped.");

        try
        {
            await initializer().ConfigureAwait(false);
            return new OnboardingStepOutcome(OnboardingStep.InitSampleLibrary, OnboardingStepStatus.Completed, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new OnboardingStepOutcome(OnboardingStep.InitSampleLibrary, OnboardingStepStatus.Degraded, ex.Message);
        }
    }

    private string ResolveConfigPath() =>
        _configPath
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioNovelify", "config.json");

    private string LlmProviderName()
    {
        try
        {
            var presence = new ConfigurationStorePresence(_configPath);
            var facts = presence.Collect();
            return facts.HasLlmConfig ? "llm" : "llm (not configured)";
        }
        catch
        {
            return "llm";
        }
    }

    private string TtsProviderName()
    {
        try
        {
            var presence = new ConfigurationStorePresence(_configPath);
            var facts = presence.Collect();
            return facts.HasTtsConfig ? "tts" : "tts (not configured)";
        }
        catch
        {
            return "tts";
        }
    }
}
