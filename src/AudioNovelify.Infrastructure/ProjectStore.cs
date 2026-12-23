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
            .OrderBy(r => r.ChapterIndex).ThenBy(r => r.Id)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Replaces a project's script rows with the given chunks using a diff-and-update strategy:
    /// unchanged rows keep their Id and render Status (so <see cref="ApplyReviewedScriptAsync"/>
    /// Id matching and completed renders survive regeneration), changed fields are updated in
    /// place, removed rows are deleted, and only genuinely new chunks are inserted.
    /// </summary>
    public Task<IReadOnlyList<ScriptRow>> ReplaceScriptAsync(
        int projectId,
        IReadOnlyList<ScriptChunk> chunks,
        string? sourceText = null,
        CancellationToken ct = default,
        IReadOnlyList<int?>? chapterIndexes = null) =>
        SqliteStorageHelper.ExecuteWriteAsync<IReadOnlyList<ScriptRow>>(dbFactory, async db =>
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new InvalidOperationException($"Project {projectId} not found.");

            var oldRows = await db.ScriptRows.Where(r => r.ProjectId == projectId).ToListAsync(ct);

            // Pass 1: match new chunks to existing rows. ScriptChunk.Id carries the ScriptRow.Id
            // when chunks came from the database (review flow); otherwise rows are matched by
            // position among rows with identical content, preserving Status for unchanged rows.
            var claimed = new HashSet<int>();
            var matchedRow = new ScriptRow?[chunks.Count];
            for (var i = 0; i < chunks.Count; i++)
            {
                var c = chunks[i];
                var byId = c.Id > 0 ? oldRows.FirstOrDefault(r => r.Id == c.Id && !claimed.Contains(r.Id)) : null;
                if (byId is not null)
                {
                    claimed.Add(byId.Id);
                    matchedRow[i] = byId;
                    continue;
                }

                // Positional match among unclaimed rows with identical speaker/text: stable when
                // the caller regenerated the same list (LLM output unchanged, re-annotated).
                var byContent = oldRows.FirstOrDefault(r =>
                    !claimed.Contains(r.Id)
                    && (chapterIndexes is null || r.ChapterIndex is null || r.ChapterIndex == chapterIndexes[i])
                    && string.Equals(r.Speaker, c.Speaker, StringComparison.OrdinalIgnoreCase)
                    && r.Text == c.Text);
                if (byContent is not null)
                {
                    claimed.Add(byContent.Id);
                    matchedRow[i] = byContent;
                }
            }

            // Chaptered scripts are read in (ChapterIndex, Id) order, and new rows always get the
            // highest Ids. So a chapter may keep existing rows only up to its first new or
            // out-of-order chunk; the rest are inserted fresh (pending) to stay in book order.
            if (chapterIndexes is not null)
            {
                var lastKeptId = new Dictionary<int, int>();
                var reordered = new HashSet<int>();
                for (var i = 0; i < chunks.Count; i++)
                {
                    var chapter = chapterIndexes[i] ?? -1;
                    if (matchedRow[i] is { } row && !reordered.Contains(chapter)
                        && row.Id > lastKeptId.GetValueOrDefault(chapter))
                    {
                        lastKeptId[chapter] = row.Id;
                        continue;
                    }

                    reordered.Add(chapter);
                    if (matchedRow[i] is { } dropped)
                        claimed.Remove(dropped.Id);
                    matchedRow[i] = null;
                }
            }

            // Pass 2: update matched rows in place, preserving Id and Status.
            for (var i = 0; i < chunks.Count; i++)
            {
                if (matchedRow[i] is not { } row)
                    continue;
                var c = chunks[i];
                var speaker = string.IsNullOrWhiteSpace(c.Speaker) ? "NARRATOR" : c.Speaker.Trim();
                row.Speaker = speaker;
                row.Text = c.Text;
                row.Emotion = c.Emotion;
                row.Intensity = c.Intensity;
                row.Instruct = c.Instruct;
                row.PauseAfterMs = c.PauseAfterMs;
                row.ChapterIndex = chapterIndexes?[i];
                // Status deliberately untouched: re-saving a script must not reset
                // rendered/failed rows back to pending.
            }

            // Pass 3: delete rows that no longer appear in the new script.
            var removed = oldRows.Where(r => !claimed.Contains(r.Id)).ToList();
            if (removed.Count > 0)
                db.ScriptRows.RemoveRange(removed);

            // Pass 4: insert only genuinely new chunks.
            for (var i = 0; i < chunks.Count; i++)
            {
                if (matchedRow[i] is not null)
                    continue;
                var c = chunks[i];
                var speaker = string.IsNullOrWhiteSpace(c.Speaker) ? "NARRATOR" : c.Speaker.Trim();
                var added = new ScriptRow
                {
                    ProjectId = projectId,
                    Speaker = speaker,
                    Text = c.Text,
                    Emotion = c.Emotion,
                    Intensity = c.Intensity,
                    Instruct = c.Instruct,
                    Status = "pending",
                    PauseAfterMs = c.PauseAfterMs,
                    ChapterIndex = chapterIndexes?[i],
                    Lang = c.Lang,
                    TranslationOf = c.TranslationOf,
                };
                db.ScriptRows.Add(added);
            }

            var existingChars = await db.Characters
                .Where(c => c.ProjectId == projectId)
                .Select(c => c.Name)
                .ToListAsync(ct);
            var seenSpeakers = new HashSet<string>(existingChars, StringComparer.OrdinalIgnoreCase);

            foreach (var c in chunks)
            {
                var speaker = string.IsNullOrWhiteSpace(c.Speaker) ? "NARRATOR" : c.Speaker.Trim();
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
                .OrderBy(r => r.ChapterIndex).ThenBy(r => r.Id)
                .ToListAsync(ct);
        }, ct);

    // ---- Per-chapter annotation checkpointing (M0 backbone) ----
    //
    // The checkpointing contract consumed by the annotation writer (AnnotationStudio):
    //   1. Append chapters one at a time with InsertChapterScriptAsync.
    //   2. After an app restart, ask GetNextChapterToAnnotateAsync for the first chapter
    //      index with no rows and resume there; chapters below it are already saved.
    //   3. Rows for a re-annotated chapter are replaced with ReplaceChapterScriptAsync
    //      (other chapters' rows and render status untouched).

    /// <summary>
    /// Appends annotated chunks as script rows for one chapter. Rows are always inserted
    /// (never matched or replaced): this is the checkpoint append path, and it must not
    /// disturb rows of other chapters or their render status.
    /// </summary>
    public Task<IReadOnlyList<ScriptRow>> InsertChapterScriptAsync(
        int projectId,
        int chapterIndex,
        IReadOnlyList<ScriptChunk> chunks,
        CancellationToken ct = default)
    {
        if (chapterIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(chapterIndex), "Chapter index must be zero-based and non-negative.");

        return SqliteStorageHelper.ExecuteWriteAsync<IReadOnlyList<ScriptRow>>(dbFactory, async db =>
        {
            _ = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new InvalidOperationException($"Project {projectId} not found.");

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
                    ChapterIndex = chapterIndex,
                };
                db.ScriptRows.Add(row);
                added.Add(row);
            }

            // Ensure speakers exist as characters (add-only; existing settings untouched).
            var existingNames = await db.Characters
                .Where(c => c.ProjectId == projectId)
                .Select(c => c.Name)
                .ToListAsync(ct);
            var seen = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
            foreach (var c in chunks)
            {
                var speaker = string.IsNullOrWhiteSpace(c.Speaker) ? "NARRATOR" : c.Speaker.Trim();
                if (seen.Add(speaker))
                    db.Characters.Add(new CharacterRow { ProjectId = projectId, Name = speaker });
            }

            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
            if (project is not null)
                project.UpdatedAtUtc = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);

            var ids = added.Select(r => r.Id).ToList();
            var saved = await db.ScriptRows
                .AsNoTracking()
                .Where(r => ids.Contains(r.Id))
                .OrderBy(r => r.Id)
                .ToListAsync(ct);
            return saved;
        }, ct);
    }

    /// <summary>
    /// Replaces every script row of one chapter with the given chunks (same transaction):
    /// old chapter rows are deleted, new rows are inserted with the chapter index, and
    /// characters seen in the new chunks are added when missing. Other chapters, and their
    /// render status, are untouched.
    /// </summary>
    public Task<IReadOnlyList<ScriptRow>> ReplaceChapterScriptAsync(
        int projectId,
        int chapterIndex,
        IReadOnlyList<ScriptChunk> chunks,
        CancellationToken ct = default)
    {
        if (chapterIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(chapterIndex), "Chapter index must be zero-based and non-negative.");

        return SqliteStorageHelper.ExecuteWriteAsync<IReadOnlyList<ScriptRow>>(dbFactory, async db =>
        {
            _ = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new InvalidOperationException($"Project {projectId} not found.");

            var old = await db.ScriptRows
                .Where(r => r.ProjectId == projectId && r.ChapterIndex == chapterIndex)
                .ToListAsync(ct);
            if (old.Count > 0)
                db.ScriptRows.RemoveRange(old);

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
                    ChapterIndex = chapterIndex,
                };
                db.ScriptRows.Add(row);
                added.Add(row);
            }

            // Ensure speakers exist as characters (add-only; existing settings untouched).
            var existingNames = await db.Characters
                .Where(c => c.ProjectId == projectId)
                .Select(c => c.Name)
                .ToListAsync(ct);
            var seen = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
            foreach (var c in chunks)
            {
                var speaker = string.IsNullOrWhiteSpace(c.Speaker) ? "NARRATOR" : c.Speaker.Trim();
                if (seen.Add(speaker))
                    db.Characters.Add(new CharacterRow { ProjectId = projectId, Name = speaker });
            }

            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
            if (project is not null)
                project.UpdatedAtUtc = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);

            var ids = added.Select(r => r.Id).ToList();
            var saved = await db.ScriptRows
                .AsNoTracking()
                .Where(r => ids.Contains(r.Id))
                .OrderBy(r => r.Id)
                .ToListAsync(ct);
            return saved;
        }, ct);
    }

    /// <summary>
    /// Returns the lowest expected chapter index whose actual row count differs from the
    /// expected count, for in-chapter resume (a chapter only partially written before a
    /// crash). Returns null when every chapter in <paramref name="expectedCounts"/> is
    /// complete.
    /// </summary>
    public async Task<int?> GetIncompleteChapterAsync(
        int projectId,
        IReadOnlyDictionary<int, int> expectedCounts,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var counts = await db.ScriptRows
            .AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.ChapterIndex != null)
            .GroupBy(r => r.ChapterIndex!.Value)
            .Select(g => new { Chapter = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        foreach (var (chapter, expected) in expectedCounts.OrderBy(kv => kv.Key))
        {
            var actual = counts.FirstOrDefault(c => c.Chapter == chapter)?.Count ?? 0;
            if (actual != expected)
                return chapter;
        }

        return null;
    }

    /// <summary>
    /// Resume helper for per-chapter annotation: returns the first chapter index (0-based,
    /// within <paramref name="expectedChapters"/>) that has no script rows. Returns null
    /// when every expected chapter already has rows. Gaps below the highest written index
    /// are found by scanning the expected range in order.
    /// </summary>
    public async Task<int?> GetNextChapterToAnnotateAsync(
        int projectId,
        int expectedChapters,
        CancellationToken ct = default)
    {
        if (expectedChapters <= 0)
            return null;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var present = await db.ScriptRows
            .AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.ChapterIndex != null)
            .Select(r => r.ChapterIndex!.Value)
            .Distinct()
            .ToListAsync(ct);

        var presentSet = new HashSet<int>(present);
        for (var chapter = 0; chapter < expectedChapters; chapter++)
        {
            if (!presentSet.Contains(chapter))
                return chapter;
        }

        return null;
    }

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

            // Capture the pre-save name set so a rename (in place OR via a new-name insert)
            // can repoint dependents that referenced the old name.
            var namesBefore = existingList.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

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

            // Repoint aliases that referenced any name that no longer exists after this
            // save (covers both in-place renames and delete-then-reinsert renames), so a
            // rename never leaves dangling AliasOf values. Same transaction as the rename.
            await RepointDanglingAliasesAsync(db, projectId, namesBefore, ct);

            project.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return match;
        }, ct);
    }

    /// <summary>
    /// Updates AliasOf references that point at names which no longer exist among the
    /// project's characters (using <paramref name="namesBefore"/> as the pre-save snapshot)
    /// to the name of the character that now carries that role. When the old name is simply
    /// gone with no successor, the reference is cleared. Callers must not have saved yet.
    /// </summary>
    private static async Task RepointDanglingAliasesAsync(
        NovelDbContext db,
        int projectId,
        HashSet<string> namesBefore,
        CancellationToken ct)
    {
        var current = await db.Characters.Where(c => c.ProjectId == projectId).ToListAsync(ct);
        var namesAfter = current.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (namesBefore.SetEquals(namesAfter))
            return;

        var removed = namesBefore.Where(n => !namesAfter.Contains(n)).ToList();
        if (removed.Count == 0)
            return;

        var added = namesAfter.Where(n => !namesBefore.Contains(n)).ToList();

        // Map each removed name to its successor: when the counts match there was exactly
        // one rename and every removed name maps to the single added name. Otherwise the
        // mapping is ambiguous and dangling references are cleared rather than guessed.
        var ambiguous = removed.Count != added.Count;
        foreach (var row in current)
        {
            var alias = (row.AliasOf ?? "").Trim();
            if (alias.Length == 0 || !removed.Contains(alias))
                continue;

            row.AliasOf = ambiguous ? "" : added[0];
        }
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
            var namesBefore = existingList.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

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

            // Repoint aliases that referenced any name removed or renamed by this save,
            // so renames never leave dangling AliasOf values (same transaction).
            await RepointDanglingAliasesAsync(db, projectId, namesBefore, ct);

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
