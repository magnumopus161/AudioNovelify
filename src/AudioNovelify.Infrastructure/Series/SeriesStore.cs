using AudioNovelify.Core;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure.Series;

/// <summary>
/// CRUD for the series backbone (M3): <see cref="SeriesRow"/> + <see cref="SeriesCharacterRow"/>
/// (character name, visual description, voice JSON, pronunciation dictionary serialized as
/// JSON inside <see cref="SeriesCharacterRow.VoiceJson"/>) plus project binding through the
/// existing nullable <see cref="ProjectRow.SeriesId"/>.
/// Follows the ProjectStore/TakeStore pattern: <see cref="IDbContextFactory{NovelDbContext}"/>
/// injected, writes through <see cref="SqliteStorageHelper.ExecuteWriteAsync"/>.
/// </summary>
public sealed class SeriesStore(IDbContextFactory<NovelDbContext> dbFactory)
{
    // ---- Series CRUD ----

    public Task<SeriesRow> CreateSeriesAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Series name is required.", nameof(name));

        return SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var trimmed = name.Trim();
            var existing = await db.Series.FirstOrDefaultAsync(
                s => s.Name == trimmed, ct);
            if (existing is not null)
                return existing;

            var series = new SeriesRow { Name = trimmed };
            db.Series.Add(series);
            await db.SaveChangesAsync(ct);
            return series;
        }, ct);
    }

    public Task RenameSeriesAsync(int seriesId, string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Series name is required.", nameof(name));

        return SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct)
                ?? throw new InvalidOperationException($"Series {seriesId} not found.");
            series.Name = name.Trim();
            await db.SaveChangesAsync(ct);
        }, ct);
    }

    public Task DeleteSeriesAsync(int seriesId, CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct);
            if (series is null)
                return;

            // Series characters cascade via FK; projects keep their (now-dangling) SeriesId
            // cleared explicitly so the binding never points at a missing series.
            var projects = await db.Projects.Where(p => p.SeriesId == seriesId).ToListAsync(ct);
            foreach (var project in projects)
                project.SeriesId = null;

            db.Series.Remove(series);
            await db.SaveChangesAsync(ct);
        }, ct);

    public async Task<SeriesRow?> GetSeriesAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, ct);
    }

    public async Task<IReadOnlyList<SeriesRow>> ListSeriesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Series.AsNoTracking()
            .OrderBy(s => s.Name)
            .ThenBy(s => s.Id)
            .ToListAsync(ct);
    }

    // ---- Series characters ----

    public Task<SeriesCharacterRow> UpsertSeriesCharacterAsync(
        int seriesId,
        string name,
        string visualDescription = "",
        string voiceJson = "",
        string pronunciationJson = "",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Character name is required.", nameof(name));

        var trimmedName = name.Trim();
        return SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            _ = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct)
                ?? throw new InvalidOperationException($"Series {seriesId} not found.");

            var existingList = await db.SeriesCharacters
                .Where(c => c.SeriesId == seriesId)
                .ToListAsync(ct);
            var match = existingList.FirstOrDefault(
                c => string.Equals(c.Name, trimmedName, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                match = new SeriesCharacterRow
                {
                    SeriesId = seriesId,
                    Name = trimmedName,
                    VisualDescription = (visualDescription ?? "").Trim(),
                    VoiceJson = voiceJson ?? "",
                };
                db.SeriesCharacters.Add(match);
            }
            else
            {
                match.VisualDescription = (visualDescription ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(voiceJson))
                    match.VoiceJson = voiceJson;
            }

            if (!string.IsNullOrWhiteSpace(pronunciationJson))
            {
                match.VoiceJson = MergePronunciation(match.VoiceJson, pronunciationJson);
            }

            await db.SaveChangesAsync(ct);
            return match;
        }, ct);
    }

    public Task<bool> RemoveSeriesCharacterAsync(int seriesId, int characterId, CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var target = await db.SeriesCharacters
                .FirstOrDefaultAsync(c => c.SeriesId == seriesId && c.Id == characterId, ct);
            if (target is null)
                return false;

            db.SeriesCharacters.Remove(target);
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

    public async Task<IReadOnlyList<SeriesCharacterRow>> GetSeriesCharactersAsync(
        int seriesId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.SeriesCharacters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
    }

    // ---- Project binding ----

    public Task<SeriesRow?> GetSeriesForProjectAsync(int projectId, CancellationToken ct = default)
    {
        return GetSeriesForProjectInternalAsync(projectId, ct);
    }

    private async Task<SeriesRow?> GetSeriesForProjectInternalAsync(int projectId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (project?.SeriesId is not int seriesId)
            return null;

        return await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, ct);
    }

    public Task BindProjectToSeriesAsync(int projectId, int seriesId, CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new InvalidOperationException($"Project {projectId} not found.");
            _ = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct)
                ?? throw new InvalidOperationException($"Series {seriesId} not found.");

            project.SeriesId = seriesId;
            project.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }, ct);

    public Task UnbindProjectFromSeriesAsync(int projectId, CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
            if (project is null)
                return;

            project.SeriesId = null;
            project.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }, ct);

    // ---- Pronunciation dictionary inside VoiceJson ----
    //
    // SeriesCharacterRow has no dedicated pronunciation column in the M0 schema, and the
    // schema is frozen (no retrofit migrations). The dictionary is stored inside VoiceJson
    // under a reserved "pronunciation" property; plain voice JSON (anything without the
    // reserved key) round-trips untouched.

    internal const string PronunciationKey = "pronunciation";

    internal static string MergePronunciation(string voiceJson, string pronunciationJson)
    {
        System.Text.Json.Nodes.JsonNode root;
        if (!string.IsNullOrWhiteSpace(voiceJson))
        {
            try
            {
                root = System.Text.Json.Nodes.JsonNode.Parse(voiceJson)
                    ?? new System.Text.Json.Nodes.JsonObject();
            }
            catch (System.Text.Json.JsonException)
            {
                // Corrupt existing payload: do not silently discard, restart the object
                // with just the pronunciation dictionary.
                root = new System.Text.Json.Nodes.JsonObject();
            }
        }
        else
        {
            root = new System.Text.Json.Nodes.JsonObject();
        }

        if (root is not System.Text.Json.Nodes.JsonObject obj)
            obj = new System.Text.Json.Nodes.JsonObject
            {
                ["voice"] = root,
            };

        obj[PronunciationKey] = System.Text.Json.Nodes.JsonNode.Parse(
            pronunciationJson) ?? new System.Text.Json.Nodes.JsonObject();
        return obj.ToJsonString();
    }

    /// <summary>
    /// Extracts the pronunciation dictionary JSON stored inside a
    /// <see cref="SeriesCharacterRow.VoiceJson"/> payload, or null when the payload
    /// carries no dictionary (or is not JSON).
    /// </summary>
    public static string? ExtractPronunciationJson(string voiceJson)
    {
        if (string.IsNullOrWhiteSpace(voiceJson))
            return null;

        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(voiceJson)
                    is System.Text.Json.Nodes.JsonObject obj
                && obj[PronunciationKey] is { } node)
            {
                return node.ToJsonString();
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Not JSON: no pronunciation to extract.
        }

        return null;
    }

    // ---- Cross-project cast helpers ----

    /// <summary>
    /// Inherited-cast resolution for a new volume: copies the series characters into the
    /// project as <see cref="CharacterRow"/> entries (name + visual/voice detail in
    /// <see cref="CharacterRow.Notes"/>), skipping names the project already has
    /// (case-insensitive). Characters already present are NOT overwritten.
    /// </summary>
    public Task<IReadOnlyList<CharacterRow>> CopySeriesCharactersToProjectAsync(
        int projectId,
        int seriesId,
        CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync<IReadOnlyList<CharacterRow>>(dbFactory, async db =>
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new InvalidOperationException($"Project {projectId} not found.");
            _ = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct)
                ?? throw new InvalidOperationException($"Series {seriesId} not found.");

            var seriesChars = await db.SeriesCharacters
                .AsNoTracking()
                .Where(c => c.SeriesId == seriesId)
                .OrderBy(c => c.Name)
                .ToListAsync(ct);

            var existingNames = await db.Characters
                .Where(c => c.ProjectId == projectId)
                .Select(c => c.Name)
                .ToListAsync(ct);
            var seen = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);

            var added = new List<CharacterRow>();
            foreach (var sc in seriesChars)
            {
                if (!seen.Add(sc.Name))
                    continue;

                var voice = string.IsNullOrWhiteSpace(sc.VoiceJson) ? "" : sc.VoiceJson;
                var row = new CharacterRow
                {
                    ProjectId = projectId,
                    Name = sc.Name,
                    Voice = voice,
                    Notes = sc.VisualDescription,
                };
                db.Characters.Add(row);
                added.Add(row);
            }

            project.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            var ids = added.Select(r => r.Id).ToList();
            if (ids.Count == 0)
                return [];

            return await db.Characters.AsNoTracking()
                .Where(c => ids.Contains(c.Id))
                .OrderBy(c => c.Name)
                .ToListAsync(ct);
        }, ct);

    /// <summary>
    /// Cross-project name lint: groups all series character names by their normalized
    /// (trimmed, case-folded) spelling and reports names whose spelling differs across
    /// the series registry and the projects bound to it — the cross-volume name
    /// fragmentation the registry is supposed to kill. Each issue lists the raw variants
    /// and where they appear.
    /// </summary>
    public Task<IReadOnlyList<NameVariantIssue>> LintCharacterNamesAsync(
        int seriesId,
        CancellationToken ct = default)
    {
        return LintCharacterNamesInternalAsync(seriesId, ct);
    }

    private async Task<IReadOnlyList<NameVariantIssue>> LintCharacterNamesInternalAsync(
        int seriesId,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var seriesChars = await db.SeriesCharacters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId)
            .ToListAsync(ct);
        var projects = await db.Projects.AsNoTracking()
            .Where(p => p.SeriesId == seriesId)
            .Select(p => new { p.Id, p.Name })
            .ToListAsync(ct);
        var projectIds = projects.Select(p => p.Id).ToList();
        var projectChars = await db.Characters.AsNoTracking()
            .Where(c => projectIds.Contains(c.ProjectId))
            .Select(c => new { c.ProjectId, c.Name })
            .ToListAsync(ct);

        var projectName = projects.ToDictionary(p => p.Id, p => p.Name);

        // Normalize: trim, collapse internal whitespace, case-fold. Names sharing a
        // normalized key but differing in raw spelling are variants of one character.
        var groups = new Dictionary<string, List<(string Raw, string Source)>>(
            StringComparer.Ordinal);

        void Add(string raw, string source)
        {
            var trimmed = (raw ?? "").Trim();
            if (trimmed.Length == 0)
                return;

            var key = string.Join(' ', trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .ToLowerInvariant();
            if (!groups.TryGetValue(key, out var list))
                groups[key] = list = [];
            list.Add((trimmed, source));
        }

        foreach (var sc in seriesChars)
            Add(sc.Name, $"series:{seriesId}");
        foreach (var pc in projectChars)
            Add(pc.Name, $"project:{projectName[pc.ProjectId]}(#{pc.ProjectId})");

        var issues = groups.Values
            .Where(list => list.Select(x => x.Raw)
                .Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(list => new NameVariantIssue(
                list[0].Raw,
                list.Select(x => x.Raw).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList(),
                list.Select(x => x.Source).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList()))
            .OrderBy(i => i.Canonical, StringComparer.Ordinal)
            .ToList();

        return issues;
    }
}

/// <summary>
/// One cross-project name-fragmentation finding from
/// <see cref="SeriesStore.LintCharacterNamesAsync"/>: several raw spellings that normalize
/// to the same character name, with every variant and the locations it appears in.
/// </summary>
public sealed record NameVariantIssue(
    string Canonical,
    IReadOnlyList<string> Variants,
    IReadOnlyList<string> Locations);