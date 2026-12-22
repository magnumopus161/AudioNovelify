using System.Text.Json;
using AudioNovelify.Core;

namespace AudioNovelify.Infrastructure.Auditions;

/// <summary>
/// Character-voice accessor used by <see cref="AuditionGridStore"/> to apply a winner to a
/// project's cast. The production implementation wraps
/// <c>ProjectStore.UpsertCharacterAsync(projectId, name, voice, aliasOf, personaDescription,
/// sampleText, referenceWavPath, notes)</c>: it must read the character's current values
/// first (UpsertCharacterAsync overwrites every field), change only <c>Voice</c>, and write
/// the rest back. Tests supply fakes; the interface exists so the store never depends on
/// the EF-backed ProjectStore directly and the wiring point stays a single seam.
/// </summary>
public interface ICharacterVoiceAccessor
{
    /// <summary>Reads one character by name within a project (null when not found).</summary>
    Task<CharacterVoiceInfo?> GetCharacterAsync(
        int projectId, string characterName, CancellationToken ct = default);

    /// <summary>
    /// Persists a character's voice change. Implementations must preserve every other
    /// field of the character (read-modify-write around ProjectStore's full overwrite).
    /// </summary>
    Task SetCharacterVoiceAsync(
        int projectId,
        string characterName,
        string newVoice,
        CancellationToken ct = default);
}

/// <summary>Minimal character projection the accessor returns.</summary>
/// <param name="Name">Character name (as stored).</param>
/// <param name="Voice">Current voice id ("" when unset).</param>
public sealed record CharacterVoiceInfo(string Name, string Voice);

/// <summary>Outcome of a winner-apply call.</summary>
public sealed record WinnerApplyResult(
    string CharacterName,
    string VoiceId,
    string PreviousVoice,
    bool Applied,
    string? Reason)
{
    public static WinnerApplyResult Success(string characterName, string voiceId, string previousVoice) =>
        new(characterName, voiceId, previousVoice, true, null);

    public static WinnerApplyResult Failure(string characterName, string voiceId, string reason) =>
        new(characterName, voiceId, "", false, reason);
}

/// <summary>
/// Persists audition grids per project as JSON files under a grids directory
/// (one file per grid, no schema changes) and applies a grid's winner voice to a
/// project character through <see cref="ICharacterVoiceAccessor"/>.
/// </summary>
/// <remarks>
/// File layout mirrors the VoicePackStore pattern: <c>{root}/{projectId}/{safeName}.audition.json</c>.
/// Grid ids are the sanitized file base names. All writes validate the grid first, so an
/// invalid grid can never be persisted.
/// </remarks>
public sealed class AuditionGridStore
{
    public const string FileExtension = ".audition.json";

    /// <summary>Sidecar marker written after a winner is applied, so the decision is auditable.</summary>
    public const string WinnerMarkerExtension = ".winner.json";

    private readonly string _rootDir;

    public AuditionGridStore(string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
            throw new ArgumentException("Grids root directory is required.", nameof(rootDir));
        _rootDir = rootDir;
    }

    public string RootDir => _rootDir;

    private string GridFilePath(int projectId, string gridId) =>
        Path.Combine(ProjectDir(projectId), StorageSafeName(gridId) + FileExtension);

    private string WinnerMarkerPath(int projectId, string gridId) =>
        Path.Combine(ProjectDir(projectId), StorageSafeName(gridId) + WinnerMarkerExtension);

    private string ProjectDir(int projectId) => Path.Combine(_rootDir, $"project_{projectId}");

    /// <summary>Filesystem-safe grid id (mirrors StoragePaths.SanitizeFileName semantics).</summary>
    internal static string StorageSafeName(string? gridId)
    {
        var fallback = "grid";
        if (string.IsNullOrWhiteSpace(gridId))
            return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(gridId.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    // ---------------------------------------------------------------- CRUD

    /// <summary>
    /// Creates or replaces a grid under an explicit id. Validates first (throws
    /// <see cref="AuditionGridException"/> for an invalid grid); stamps
    /// <see cref="AuditionGrid.UpdatedAtUtc"/> on save. The id is filesystem-sanitized;
    /// callers should pass a stable slug (e.g. the grid name).
    /// </summary>
    public AuditionGrid Save(int projectId, string gridId, AuditionGrid grid, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grid);
        grid.Validate();

        var toWrite = grid with { UpdatedAtUtc = DateTime.UtcNow };

        Directory.CreateDirectory(ProjectDir(projectId));
        var json = toWrite.ToJson();
        File.WriteAllText(GridFilePath(projectId, gridId), json);
        return toWrite;
    }

    /// <summary>
    /// The applied-winner marker for a grid (voice id + time), or null when no winner has
    /// been applied through <see cref="ApplyWinnerAsync"/>.
    /// </summary>
    public AppliedWinnerInfo? GetAppliedWinner(int projectId, string gridId, CancellationToken ct = default)
    {
        var path = WinnerMarkerPath(projectId, gridId);
        if (!File.Exists(path))
            return null;
        return JsonSerializer.Deserialize<AppliedWinnerInfo>(File.ReadAllText(path));
    }

    private void WriteWinnerMarker(int projectId, string gridId, string voiceId)
    {
        var marker = new AppliedWinnerInfo { VoiceId = voiceId, AppliedAtUtc = DateTime.UtcNow };
        File.WriteAllText(
            WinnerMarkerPath(projectId, gridId),
            JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Reads one grid by id within a project. Throws <see cref="KeyNotFoundException"/>
    /// when the grid does not exist.
    /// </summary>
    public AuditionGrid Get(int projectId, string gridId, CancellationToken ct = default)
    {
        var path = GridFilePath(projectId, gridId);
        if (!File.Exists(path))
            throw new KeyNotFoundException($"Audition grid '{gridId}' not found for project {projectId}.");

        return AuditionGrid.FromJson(File.ReadAllText(path));
    }

    /// <summary>
    /// All grids for a project (filename order), or an empty list when the project has none.
    /// Corrupt files surface as <see cref="AuditionGridException"/> (never silently skipped:
    /// a corrupted grid must be visible, not lost).
    /// </summary>
    public IReadOnlyList<AuditionGrid> List(int projectId, CancellationToken ct = default)
    {
        var dir = ProjectDir(projectId);
        if (!Directory.Exists(dir))
            return [];

        return Directory.EnumerateFiles(dir, "*" + FileExtension)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f => AuditionGrid.FromJson(File.ReadAllText(f)))
            .ToList();
    }

    /// <summary>Deletes one grid. Returns false when it did not exist.</summary>
    public bool Delete(int projectId, string gridId, CancellationToken ct = default)
    {
        var path = GridFilePath(projectId, gridId);
        if (!File.Exists(path))
            return false;
        File.Delete(path);
        return true;
    }

    /// <summary>
    /// Computes the winner and applies it to the grid's character through the accessor.
    /// Fails (returns a failure result, changes nothing) when the grid has no cells, no
    /// character name, the character does not exist, or the winner has no voice id.
    /// </summary>
    public async Task<WinnerApplyResult> ApplyWinnerAsync(
        int projectId,
        string gridId,
        ICharacterVoiceAccessor accessor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(accessor);

        var grid = Get(projectId, gridId, ct);
        if (grid.CharacterName.Trim().Length == 0)
            return WinnerApplyResult.Failure(grid.Name, "", "Grid has no character name.");

        var winner = grid.BestCell();
        if (winner is null)
            return WinnerApplyResult.Failure(grid.Name, "", "Grid has no candidate voices.");

        var voiceId = winner.VoiceId.Trim();
        if (voiceId.Length == 0)
            return WinnerApplyResult.Failure(grid.Name, "", "Winner cell has no voice id.");

        var character = await accessor.GetCharacterAsync(projectId, grid.CharacterName, ct);
        if (character is null)
            return WinnerApplyResult.Failure(grid.Name, voiceId, $"Character '{grid.CharacterName}' not found.");

        var previousVoice = character.Voice ?? "";
        await accessor.SetCharacterVoiceAsync(projectId, grid.CharacterName, voiceId, ct);

        // Sidecar marker keeps the applied decision auditable without touching the
        // grid's own (pure data) shape.
        WriteWinnerMarker(projectId, gridId, voiceId);

        return WinnerApplyResult.Success(grid.Name, voiceId, previousVoice);
    }

    // ---------------------------------------------------------------- export

    /// <summary>
    /// Writes the shareable JSON report for one grid (voices, ratings, winner, sample text)
    /// and returns the report. Also returned by <see cref="BuildReport"/> for in-memory use.
    /// </summary>
    public async Task<AuditionReport> ExportReportAsync(
        int projectId,
        string gridId,
        string outputPath,
        CancellationToken ct = default)
    {
        var grid = Get(projectId, gridId, ct);
        var share = AuditionReport.FromGrid(grid);
        var json = share.ToJson();

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(outputPath, json, ct);
        return share;
    }

    /// <summary>Builds the share report from an in-memory grid (validates first).</summary>
    public static AuditionReport BuildReport(AuditionGrid grid, DateTime? generatedAtUtc = null) =>
        AuditionReport.FromGrid(grid, generatedAtUtc);
}

/// <summary>Persisted applied-winner marker sidecar (not part of the grid's pure shape).</summary>
public sealed class AppliedWinnerInfo
{
    public string VoiceId { get; set; } = "";
    public DateTime AppliedAtUtc { get; set; } = DateTime.UtcNow;
}