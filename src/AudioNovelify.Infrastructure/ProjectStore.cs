using AudioNovelify.Core;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure;

public sealed record ProjectSummary(
    int Id,
    string Name,
    string Description,
    int ScriptCount,
    int RenderedCount,
    int CharacterCount,
    DateTime UpdatedAtUtc);

public sealed class ProjectStore(IDbContextFactory<NovelDbContext> dbFactory)
{
    public async Task<IReadOnlyList<ProjectSummary>> ListSummariesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var projects = await db.Projects.AsNoTracking().ToListAsync(ct);
        var scriptStats = await db.ScriptRows
            .AsNoTracking()
            .Where(r => r.ProjectId != null)
            .GroupBy(r => r.ProjectId!.Value)
            .Select(g => new
            {
                ProjectId = g.Key,
                Total = g.Count(),
                Done = g.Count(r => r.Status == "done"),
            })
            .ToDictionaryAsync(x => x.ProjectId, ct);

        var charCounts = await db.Characters
            .AsNoTracking()
            .GroupBy(c => c.ProjectId)
            .Select(g => new { ProjectId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ProjectId, x => x.Count, ct);

        return projects
            .Select(p =>
            {
                scriptStats.TryGetValue(p.Id, out var st);
                charCounts.TryGetValue(p.Id, out var cc);
                return new ProjectSummary(
                    p.Id,
                    p.Name,
                    p.Description,
                    st?.Total ?? 0,
                    st?.Done ?? 0,
                    cc,
                    p.UpdatedAtUtc);
            })
            .OrderByDescending(s => s.UpdatedAtUtc)
            .ThenByDescending(s => s.Id)
            .ToList();
    }

    public async Task<ProjectRow?> GetProjectAsync(int projectId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct);
    }

    public Task<ProjectRow> CreateProjectAsync(
        string name,
        string description = "",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Project name is required.", nameof(name));

        return SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var now = DateTime.UtcNow;
            var project = new ProjectRow
            {
                Name = name.Trim(),
                Description = (description ?? "").Trim(),
                SourceText = "",
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };

            db.Projects.Add(project);
            await db.SaveChangesAsync(ct);
            return project;
        }, ct);
    }

    public Task UpdateProjectAsync(
        int projectId,
        string name,
        string description = "",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Project name is required.", nameof(name));

        return SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new InvalidOperationException($"Project {projectId} not found.");

            project.Name = name.Trim();
            project.Description = (description ?? "").Trim();
            project.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }, ct);
    }

    public Task SaveSourceTextAsync(int projectId, string sourceText, CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new InvalidOperationException($"Project {projectId} not found.");

            project.SourceText = sourceText ?? "";
            project.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }, ct);

    public Task DeleteProjectAsync(int projectId, CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var scripts = await db.ScriptRows.Where(r => r.ProjectId == projectId).ToListAsync(ct);
            if (scripts.Count > 0)
                db.ScriptRows.RemoveRange(scripts);

            var chars = await db.Characters.Where(c => c.ProjectId == projectId).ToListAsync(ct);
            if (chars.Count > 0)
                db.Characters.RemoveRange(chars);

            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
            if (project is not null)
                db.Projects.Remove(project);

            await db.SaveChangesAsync(ct);
        }, ct);

    public async Task<IReadOnlyList<ScriptRow>> GetScriptRowsAsync(int projectId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.ScriptRows
            .AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderBy(r => r.Id)
            .ToListAsync(ct);
    }

    public Task<IReadOnlyList<ScriptRow>> ReplaceScriptAsync(
        int projectId,
        IReadOnlyList<ScriptChunk> chunks,
        string? sourceText = null,
        CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync<IReadOnlyList<ScriptRow>>(dbFactory, async db =>
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new InvalidOperationException($"Project {projectId} not found.");

            var oldRows = await db.ScriptRows.Where(r => r.ProjectId == projectId).ToListAsync(ct);
            if (oldRows.Count > 0)
                db.ScriptRows.RemoveRange(oldRows);

            var existingChars = await db.Characters
                .Where(c => c.ProjectId == projectId)
                .Select(c => c.Name)
                .ToListAsync(ct);
            var seenSpeakers = new HashSet<string>(existingChars, StringComparer.OrdinalIgnoreCase);

            foreach (var c in chunks)
            {
                var speaker = string.IsNullOrWhiteSpace(c.Speaker) ? "NARRATOR" : c.Speaker.Trim();
                db.ScriptRows.Add(new ScriptRow
                {
                    ProjectId = projectId,
                    Speaker = speaker,
                    Text = c.Text,
                    Emotion = c.Emotion,
                    Intensity = c.Intensity,
                    Instruct = c.Instruct,
                    Status = "pending",
                    PauseAfterMs = c.PauseAfterMs,
                });

                if (seenSpeakers.Add(speaker))
                {
                    db.Characters.Add(new CharacterRow
                    {
                        ProjectId = projectId,
                        Name = speaker,
                        Voice = "",
                    });
                }
            }

            if (sourceText is not null)
                project.SourceText = sourceText;
            project.UpdatedAtUtc = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);

            return await db.ScriptRows
                .AsNoTracking()
                .Where(r => r.ProjectId == projectId)
                .OrderBy(r => r.Id)
                .ToListAsync(ct);
        }, ct);

    public Task ApplyReviewedScriptAsync(
        int projectId,
        IReadOnlyList<ScriptChunk> reviewed,
        CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var rows = await db.ScriptRows
                .Where(r => r.ProjectId == projectId)
                .ToDictionaryAsync(r => r.Id, ct);

            foreach (var c in reviewed)
            {
                if (!rows.TryGetValue(c.Id, out var row))
                    continue;
                row.Emotion = c.Emotion;
                row.Intensity = c.Intensity;
                row.Instruct = c.Instruct;
            }

            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
            if (project is not null)
                project.UpdatedAtUtc = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);
        }, ct);

    public Task<int> ResetFailedToPendingAsync(int projectId, CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var failed = await db.ScriptRows
                .Where(r => r.ProjectId == projectId && r.Status == "error")
                .ToListAsync(ct);

            foreach (var row in failed)
                row.Status = "pending";

            if (failed.Count > 0)
            {
                var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
                if (project is not null)
                    project.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }

            return failed.Count;
        }, ct);

    public async Task<IReadOnlyList<CharacterRow>> GetCharactersAsync(int projectId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Characters
            .AsNoTracking()
            .Where(c => c.ProjectId == projectId)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
    }

    public Task<CharacterRow> UpsertCharacterAsync(
        int projectId,
        string name,
        string voice,
        string aliasOf,
        string personaDescription,
        string sampleText,
        string referenceWavPath,
        string notes = "",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Character name is required.", nameof(name));

        var trimmedName = name.Trim();
        return SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new InvalidOperationException($"Project {projectId} not found.");

            var existingList = await db.Characters.Where(c => c.ProjectId == projectId).ToListAsync(ct);
            var match = existingList.FirstOrDefault(c => string.Equals(c.Name, trimmedName, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                match = new CharacterRow
                {
                    ProjectId = projectId,
                    Name = trimmedName,
                    Voice = (voice ?? "").Trim(),
                    AliasOf = (aliasOf ?? "").Trim(),
                    PersonaDescription = (personaDescription ?? "").Trim(),
                    SampleText = (sampleText ?? "").Trim(),
                    ReferenceWavPath = (referenceWavPath ?? "").Trim(),
                    Notes = (notes ?? "").Trim(),
                };
                db.Characters.Add(match);
            }
            else
            {
                match.Name = trimmedName;
                match.Voice = (voice ?? "").Trim();
                match.AliasOf = (aliasOf ?? "").Trim();
                match.PersonaDescription = (personaDescription ?? "").Trim();
                match.SampleText = (sampleText ?? "").Trim();
                match.ReferenceWavPath = (referenceWavPath ?? "").Trim();
                match.Notes = (notes ?? "").Trim();
            }

            project.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return match;
        }, ct);
    }

    public Task SaveCharactersAsync(
        int projectId,
        IReadOnlyList<CharacterRow> characters,
        CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new InvalidOperationException($"Project {projectId} not found.");

            var existingList = await db.Characters.Where(c => c.ProjectId == projectId).ToListAsync(ct);

            foreach (var input in characters)
            {
                var trimmedName = (input.Name ?? "").Trim();
                if (trimmedName.Length == 0)
                    continue;

                var match = (input.Id > 0 ? existingList.FirstOrDefault(c => c.Id == input.Id) : null)
                    ?? existingList.FirstOrDefault(c => string.Equals(c.Name, trimmedName, StringComparison.OrdinalIgnoreCase));

                if (match is null)
                {
                    var added = new CharacterRow
                    {
                        ProjectId = projectId,
                        Name = trimmedName,
                        Voice = (input.Voice ?? "").Trim(),
                        AliasOf = (input.AliasOf ?? "").Trim(),
                        PersonaDescription = (input.PersonaDescription ?? "").Trim(),
                        SampleText = (input.SampleText ?? "").Trim(),
                        ReferenceWavPath = (input.ReferenceWavPath ?? "").Trim(),
                        Notes = (input.Notes ?? "").Trim(),
                    };
                    db.Characters.Add(added);
                    existingList.Add(added);
                }
                else
                {
                    match.Name = trimmedName;
                    match.Voice = (input.Voice ?? "").Trim();
                    match.AliasOf = (input.AliasOf ?? "").Trim();
                    match.PersonaDescription = (input.PersonaDescription ?? "").Trim();
                    match.SampleText = (input.SampleText ?? "").Trim();
                    match.ReferenceWavPath = (input.ReferenceWavPath ?? "").Trim();
                    match.Notes = (input.Notes ?? "").Trim();
                }
            }

            project.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }, ct);

    public Task DeleteCharacterAsync(int projectId, int characterId, CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var target = await db.Characters
                .FirstOrDefaultAsync(c => c.ProjectId == projectId && c.Id == characterId, ct);
            if (target is null)
                return;

            var others = await db.Characters
                .Where(c => c.ProjectId == projectId && c.Id != characterId)
                .ToListAsync(ct);
            foreach (var other in others)
            {
                if (string.Equals(other.AliasOf.Trim(), target.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                    other.AliasOf = "";
            }

            db.Characters.Remove(target);
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
            if (project is not null)
                project.UpdatedAtUtc = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);
        }, ct);

    public Task<IReadOnlyList<CharacterRow>> SyncCharactersFromScriptAsync(int projectId, CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync<IReadOnlyList<CharacterRow>>(dbFactory, async db =>
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new InvalidOperationException($"Project {projectId} not found.");

            var existingNames = await db.Characters
                .Where(c => c.ProjectId == projectId)
                .Select(c => c.Name)
                .ToListAsync(ct);
            var seen = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);

            var speakers = await db.ScriptRows
                .AsNoTracking()
                .Where(r => r.ProjectId == projectId)
                .Select(r => r.Speaker)
                .Distinct()
                .ToListAsync(ct);

            var addedAny = false;
            foreach (var raw in speakers)
            {
                var speaker = (raw ?? "").Trim();
                if (speaker.Length == 0 || !seen.Add(speaker))
                    continue;

                db.Characters.Add(new CharacterRow
                {
                    ProjectId = projectId,
                    Name = speaker,
                    Voice = "",
                });
                addedAny = true;
            }

            if (addedAny)
            {
                project.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }

            return await db.Characters
                .AsNoTracking()
                .Where(c => c.ProjectId == projectId)
                .OrderBy(c => c.Name)
                .ToListAsync(ct);
        }, ct);
}
