namespace AudioNovelify.Distribution;

/// <summary>
/// What one export run operates on: a source audio file (typically the merged/mixed wav)
/// plus free-form outputs collected along the way. Pure data; Core has no knowledge of exports.
/// </summary>
public sealed record ExportContext(
    string SourceAudioPath,
    string OutputFolder);

/// <summary>One artifact produced by an export step (relative to the output folder unless absolute).</summary>
public sealed record ManifestArtifact(string Kind, string Path, string? Sha256 = null);

/// <summary>One step in an export run: its id, what it produced, free-form measurements.</summary>
public sealed record ManifestStepResult(
    string StepId,
    bool Ok,
    IReadOnlyList<ManifestArtifact>? Artifacts = null,
    IReadOnlyDictionary<string, string>? Measurements = null,
    string? Error = null);

/// <summary>The result of one full orchestrator run, serialized to manifest.json.</summary>
public sealed record ExportManifest(
    string ProfileId,
    DateTimeOffset StartedUtc,
    DateTimeOffset CompletedUtc,
    bool Succeeded,
    IReadOnlyList<ManifestStepResult> Steps);

/// <summary>One planned export step: a name plus a runner (kept as a closure so profiles stay pure).</summary>
public sealed record ExportStep(
    string Id,
    string Description,
    Func<ExportContext, CancellationToken, Task<ManifestStepResult>> Run);

/// <summary>
/// One distribution format (podcast MP3, audiobook M4B, video MP4, ...).
/// Profiles build a sequence of steps; they never run processes themselves.
/// </summary>
public interface IExportProfile
{
    /// <summary>Stable machine id (e.g. "podcast-mp3"); used as the profile id in manifests.</summary>
    string Id { get; }

    /// <summary>Human-readable name for the UI.</summary>
    string DisplayName { get; }

    /// <summary>Builds the ordered step sequence for one export run. Pure: no IO.</summary>
    IReadOnlyList<ExportStep> BuildPlan(ExportContext context);
}

/// <summary>Result of running an orchestrator: the manifest plus per-step outcomes.</summary>
public sealed record PublishPackResult(ExportManifest Manifest, bool Succeeded);