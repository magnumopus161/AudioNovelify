using AudioNovelify.AnnotationStudio;
using AudioNovelify.Core;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure.Series;

/// <summary>
/// Series memory (M3, story-intel F1): persists the <see cref="SceneSummaryAccumulator"/>
/// state of finished volumes and seeds new volumes from it. Stored as a
/// <see cref="UndoJournalRow"/> with <c>OpKind = "series_memory"</c> and
/// <c>ProjectId = the series id</c> — the M0 journal table is the durable, versioned
/// place for serialized snapshots and the M0 schema is deliberately frozen, so no new
/// table or column is introduced.
/// </summary>
public sealed class SeriesMemoryStore(IDbContextFactory<NovelDbContext> dbFactory)
{
    /// <summary>OpKind identifying series-memory journal entries.</summary>
    public const string MemoryOpKind = "series_memory";

    /// <summary>
    /// Serializes and stores the current accumulator state as the memory of a volume.
    /// <paramref name="projectId"/> identifies the source project (kept in the entry for
    /// diagnosis; the journal row is keyed by series).
    /// </summary>
    public Task SaveMemoryAsync(
        int seriesId,
        int projectId,
        SceneSummaryAccumulator accumulator,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(accumulator);

        return SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            _ = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct)
                ?? throw new InvalidOperationException($"Series {seriesId} not found.");

            var state = SeriesMemorySerializer.Capture(accumulator);
            var payload = new
            {
                SeriesId = seriesId,
                SourceProjectId = projectId,
                SavedAtUtc = DateTime.UtcNow,
                SceneCount = state.SceneCount,
                Scenes = state.Scenes,
                KnownCharacters = state.KnownCharacters,
            };

            db.UndoJournal.Add(new UndoJournalRow
            {
                ProjectId = seriesId,
                OpKind = MemoryOpKind,
                PayloadJson = JsonSerializerHelpers.Serialize(payload),
                CreatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }, ct);
    }

    /// <summary>
    /// Loads the latest stored memory snapshot for a series. Null when the series has no
    /// saved memory yet.
    /// </summary>
    public async Task<SeriesMemorySnapshot?> LoadMemoryAsync(
        int seriesId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var latest = await db.UndoJournal.AsNoTracking()
            .Where(j => j.ProjectId == seriesId && j.OpKind == MemoryOpKind)
            .OrderByDescending(j => j.Id)
            .FirstOrDefaultAsync(ct);

        if (latest is null)
            return null;

        using var doc = System.Text.Json.JsonDocument.Parse(latest.PayloadJson);
        var root = doc.RootElement;
        var scenes = new List<string>();
        if (root.TryGetProperty("Scenes", out var scenesEl) && scenesEl.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var el in scenesEl.EnumerateArray())
            {
                if (el.ValueKind == System.Text.Json.JsonValueKind.String)
                    scenes.Add(el.GetString()!);
            }
        }

        var characters = new List<string>();
        if (root.TryGetProperty("KnownCharacters", out var charsEl) && charsEl.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var el in charsEl.EnumerateArray())
            {
                if (el.ValueKind == System.Text.Json.JsonValueKind.String)
                    characters.Add(el.GetString()!);
            }
        }

        return new SeriesMemorySnapshot(
            scenes,
            characters,
            root.TryGetProperty("SourceProjectId", out var src)
                && src.ValueKind == System.Text.Json.JsonValueKind.Number
                ? src.GetInt32()
                : (int?)null);
    }

    /// <summary>
    /// Seeds a fresh project's annotation from the series memory: restores the stored
    /// scenes into a new accumulator and ensures the known characters exist as project
    /// character rows (add-only; existing settings untouched), so volume N+1 starts with
    /// volume 1..N's cast and story state.
    /// </summary>
    public Task<SceneSummaryAccumulator?> SeedAnnotationAsync(
        int projectId,
        CancellationToken ct = default)
    {
        return SeedAnnotationInternalAsync(projectId, ct);
    }

    private async Task<SceneSummaryAccumulator?> SeedAnnotationInternalAsync(
        int projectId,
        CancellationToken ct)
    {
        var seriesId = await GetSeriesIdAsync(projectId, ct);
        if (seriesId is not int sid)
            return null;

        var snapshot = await LoadMemoryAsync(sid, ct);
        if (snapshot is null)
            return null;

        var accumulator = new SceneSummaryAccumulator();
        SeriesMemorySerializer.Restore(accumulator, new SeriesMemoryState(
            snapshot.Scenes.Count, snapshot.Scenes, snapshot.KnownCharacters));

        await SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
            if (project is null)
                return;

            var existingNames = await db.Characters
                .Where(c => c.ProjectId == projectId)
                .Select(c => c.Name)
                .ToListAsync(ct);
            var seen = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
            foreach (var name in snapshot.KnownCharacters)
            {
                if (!string.IsNullOrWhiteSpace(name) && seen.Add(name.Trim()))
                {
                    db.Characters.Add(new CharacterRow
                    {
                        ProjectId = projectId,
                        Name = name.Trim(),
                    });
                }
            }

            project.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }, ct);

        return accumulator;
    }

    private async Task<int?> GetSeriesIdAsync(int projectId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId, ct);
        return project?.SeriesId;
    }

    /// <summary>
    /// Replaces a project's script rows from annotated chunks (used by callers that
    /// persist annotations alongside seeding) — kept as a thin pass-through so the seed
    /// path never needs ProjectStore internals.
    /// </summary>
    public Task<IReadOnlyList<ScriptRow>> PersistChunksAsync(
        int projectId,
        IReadOnlyList<ScriptChunk> chunks,
        CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync<IReadOnlyList<ScriptRow>>(dbFactory, async db =>
        {
            var added = new List<ScriptRow>(chunks.Count);
            foreach (var c in chunks)
            {
                var speaker = string.IsNullOrWhiteSpace(c.Speaker) ? "NARRATOR" : c.Speaker.Trim();
                var row = new ScriptRow
                {
                    ProjectId = projectId,
                    Speaker = speaker,
                    Text = c.Text,
                    Emotion = c.Emotion,
                    Intensity = c.Intensity,
                    Instruct = c.Instruct,
                    Status = "pending",
                    PauseAfterMs = c.PauseAfterMs,
                };
                db.ScriptRows.Add(row);
                added.Add(row);
            }

            await db.SaveChangesAsync(ct);

            var ids = added.Select(r => r.Id).ToList();
            return ids.Count == 0
                ? []
                : await db.ScriptRows.AsNoTracking()
                    .Where(r => ids.Contains(r.Id))
                    .OrderBy(r => r.Id)
                    .ToListAsync(ct);
        }, ct);

    private static class JsonSerializerHelpers
    {
        public static string Serialize<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value);
    }
}

/// <summary>
/// A loaded series-memory snapshot: the condensed scene summaries and known characters
/// stored for a series, plus the project the memory was saved from (when recorded).
/// </summary>
public sealed record SeriesMemorySnapshot(
    IReadOnlyList<string> Scenes,
    IReadOnlyList<string> KnownCharacters,
    int? SourceProjectId);