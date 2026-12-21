using System.Text.Json;

namespace AudioNovelify.UI;

/// <summary>
/// One scene-level sound cue persisted alongside a project's script rows.
/// Mirrors <c>AudioNovelify.AnnotationStudio.SceneCue</c> but lives in UI so the
/// store has no dependency on AnnotationStudio (which the Uno app does not
/// reference). DB follow-up: when Infrastructure grows a scene-cue table
/// (M2/SoundStage wiring), move persistence there and delete this sidecar.
/// </summary>
public sealed record SceneCueRecord(
    int SectionIndex,
    string Mood,
    string Ambience,
    string Location,
    IReadOnlyList<string> Characters,
    string? ImagePromptHint);

/// <summary>
/// Persists scene cues to a JSON sidecar file next to the project's data
/// directory (<c>projects/project_{id}/scene_cues.json</c>) because the current
/// ProjectStore/NovelDbContext API has no scene-cue storage. Writes are atomic
/// (temp file + overwrite) and tolerant of a missing/corrupt file.
/// </summary>
public sealed class SceneCueStore
{
    public const string FileName = "scene_cues.json";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Path of the sidecar for a project root directory.</summary>
    public static string PathFor(string projectRootDir) =>
        Path.Combine(projectRootDir, FileName);

    public async Task SaveAsync(string projectRootDir, IReadOnlyList<SceneCueRecord> cues, CancellationToken ct = default)
    {
        Directory.CreateDirectory(projectRootDir);
        var path = PathFor(projectRootDir);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(cues, Options), ct);
        File.Move(temp, path, overwrite: true);
    }

    public async Task<IReadOnlyList<SceneCueRecord>> LoadAsync(string projectRootDir, CancellationToken ct = default)
    {
        var path = PathFor(projectRootDir);
        if (!File.Exists(path))
            return [];

        try
        {
            var json = await File.ReadAllTextAsync(path, ct);
            return JsonSerializer.Deserialize<List<SceneCueRecord>>(json) ?? [];
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
        {
            // Corrupt sidecar: treat as empty rather than failing annotation.
            System.Diagnostics.Trace.TraceWarning($"Scene cue sidecar '{path}' was unreadable: {ex.Message}");
            return [];
        }
    }
}