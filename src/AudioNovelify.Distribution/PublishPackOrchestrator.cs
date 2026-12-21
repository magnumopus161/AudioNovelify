using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioNovelify.Distribution;

/// <summary>
/// Runs an <see cref="IExportProfile"/>'s step sequence in order, stops at the first
/// failed step, and writes a result <c>manifest.json</c> into the output folder.
/// Steps are pure closures over <see cref="ExportContext"/>; nothing here launches
/// processes directly (the steps own their own IO).
/// </summary>
public sealed class PublishPackOrchestrator
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Runs every step of the profile in order; always returns a manifest (Succeeded=false marks failure).</summary>
    public async Task<PublishPackResult> RunAsync(
        IExportProfile profile,
        ExportContext context,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(context);

        var startedUtc = DateTimeOffset.UtcNow;
        var steps = new List<ManifestStepResult>();
        var succeeded = true;

        foreach (var step in profile.BuildPlan(context))
        {
            ManifestStepResult result;
            try
            {
                result = await step.Run(context, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // caller cancelled; propagate, don't record as a step failure.
            }
            catch (Exception ex)
            {
                result = new ManifestStepResult(step.Id, false, Error: ex.Message);
            }

            // A step that reports !Ok without an error string still counts as a failure
            // so the manifest and the return value agree.
            if (!result.Ok && succeeded)
            {
                succeeded = false;
                steps.Add(result);
                break; // stop at first failure; later steps depend on earlier outputs.
            }

            steps.Add(result);
        }

        var manifest = new ExportManifest(
            profile.Id,
            startedUtc,
            DateTimeOffset.UtcNow,
            succeeded,
            steps);

        WriteManifest(context.OutputFolder, manifest);
        return new PublishPackResult(manifest, succeeded);
    }

    /// <summary>Writes (or rewrites) manifest.json in the output folder. Creates the folder if needed.</summary>
    public static void WriteManifest(string outputFolder, ExportManifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFolder);
        ArgumentNullException.ThrowIfNull(manifest);

        Directory.CreateDirectory(outputFolder);
        var path = Path.Combine(outputFolder, "manifest.json");
        var json = JsonSerializer.Serialize(manifest, ManifestJsonOptions);
        // Atomic-ish: write to temp then move, so a crash never leaves a half manifest.
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Parses a manifest.json written by <see cref="WriteManifest"/> (used by tests and the UI).</summary>
    public static ExportManifest ReadManifest(string manifestPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        return JsonSerializer.Deserialize<ExportManifest>(File.ReadAllText(manifestPath), ManifestJsonOptions)
            ?? throw new InvalidDataException("manifest.json is empty or invalid.");
    }
}

/// <summary>Shared JSON options for distribution artifacts (manifest, loudness report).</summary>
internal static class DistributionJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}