using System.Diagnostics;
using System.Text.Json;
using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Undo;

/// <summary>
/// The four script-row edit fields the editor UI can change and the journal
/// snapshots/restores: text, emotion, speaker, and pause-after.
/// </summary>
/// <remarks>
/// Deliberately a snapshot-only projection: the journal never touches any other
/// <see cref="ScriptRow"/> column (status, timestamps, render fields stay owned
/// by the pipeline), so a restored journal entry cannot resurrect stale render state.
/// </remarks>
public sealed record RowEditSnapshot(
    string Text,
    string Emotion,
    string Speaker,
    int? PauseAfterMs)
{
    /// <summary>
    /// Writes the four fields onto a row. When what is spoken changes, rendered
    /// (or failed) audio no longer matches, so the row goes back to 'pending'.
    /// </summary>
    internal void ApplyTo(ScriptRow row)
    {
        if (row.Text != Text || row.Emotion != Emotion || row.Speaker != Speaker)
        {
            row.Status = "pending";
            row.StartedAtUtc = null;
        }

        row.Text = Text;
        row.Emotion = Emotion;
        row.Speaker = Speaker;
        row.PauseAfterMs = PauseAfterMs;
    }
}

/// <summary>
/// Persists script-row edit history into the M0 <c>undo_journal</c> table
/// (<see cref="UndoJournalRow"/>). Snapshot/restore lives here; the
/// Ctrl+Z-shaped <c>Undo()/Redo()/CanUndo</c> facade lives in
/// <see cref="UndoRedoService"/> (same assembly, plain net10.0 so it is
/// testable without the Uno desktop target).
/// </summary>
/// <remarks>
/// Journal rules:
/// <list type="bullet">
/// <item>One row per edit. <c>OpKind</c> is <c>"script_row_edit"</c>;
/// <c>PayloadJson</c> holds a <see cref="RowEditSnapshotJson"/> with the OLD
/// values plus the row/project ids. Restoring re-applies exactly those four
/// fields, by id.</item>
/// <item>Undo is destructive to the redo stack: applying an entry marks it
/// restored and deletes every newer entry (a fresh edit after an undo forks
/// the history, standard linear-undo semantics).</item>
/// <item>Pruning: after every journal write, entries beyond
/// <see cref="DefaultMaxEntriesPerProject"/> (200) per project are deleted in a
/// single batched statement. The newest entries are always kept.</item>
/// <item>A payload that will not deserialize (corrupt, hand-edited, or written
/// by a future schema) is skipped with a warning (see <see cref="WarnSink"/>)
/// and deleted, so it can never wedge Undo.</item>
/// <item>Writes go through <see cref="SqliteStorageHelper.ExecuteWriteAsync"/>
/// so transient SQLite lock/readonly errors retry with a fresh context,
/// matching TakeStore.</item>
/// </list>
/// </remarks>
public sealed class UndoJournalStore(IDbContextFactory<NovelDbContext> dbFactory)
{
    /// <summary>Operation kind written for script-row edit journal entries.</summary>
    public const string OpKindScriptRowEdit = "script_row_edit";

    /// <summary>How many journal entries are kept per project (older ones pruned on write).</summary>
    public const int DefaultMaxEntriesPerProject = 200;

    /// <summary>Optional sink for skip warnings; defaults to <see cref="Trace.TraceWarning"/>.</summary>
    public Action<string>? WarnSink { get; set; }

    private void Warn(string message)
    {
        if (WarnSink is not null)
            WarnSink(message);
        else
            Trace.TraceWarning(message);
    }

    /// <summary>
    /// Reads one script row and journals the CURRENT values of the four editable
    /// fields, to be re-applied by <see cref="UndoLastEditAsync"/>. Call this
    /// BEFORE applying the edit. A missing row is not an error (nothing to undo);
    /// returns the journal id or null.
    /// </summary>
    public async Task<int?> JournalBeforeEditAsync(
        int rowId,
        int? projectId,
        CancellationToken ct = default)
    {
        if (rowId <= 0)
            throw new ArgumentOutOfRangeException(nameof(rowId), rowId, "Row id must be positive.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var snapshot = await db.ScriptRows
            .AsNoTracking()
            .Where(r => r.Id == rowId)
            .Select(r => new RowEditSnapshotJson(
                r.Id, r.ProjectId, r.Text, r.Emotion, r.Speaker, r.PauseAfterMs))
            .FirstOrDefaultAsync(ct);
        if (snapshot is null)
            return null;

        return await AppendEntryAsync(snapshot, ct);
    }

    /// <summary>
    /// Journals a snapshot the caller already holds (the UI's in-memory row state
    /// before it writes to the database). No database read happens here; the
    /// entry is appended and pruned like any other.
    /// </summary>
    public async Task<int> JournalSnapshotAsync(
        int rowId,
        int? projectId,
        RowEditSnapshot snapshot,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (rowId <= 0)
            throw new ArgumentOutOfRangeException(nameof(rowId), rowId, "Row id must be positive.");

        return await AppendEntryAsync(
            new RowEditSnapshotJson(rowId, projectId, snapshot.Text, snapshot.Emotion, snapshot.Speaker, snapshot.PauseAfterMs),
            ct);
    }

    /// <summary>
    /// Whether an unapplied journal entry exists for the project (Undo available).
    /// </summary>
    public async Task<bool> CanUndoAsync(int? projectId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.UndoJournal.AnyAsync(
            j => j.ProjectId == projectId
                && j.OpKind == OpKindScriptRowEdit
                && !j.IsRestored,
            ct);
    }

    /// <summary>
    /// Pops the newest unapplied entry for the project and re-applies its
    /// snapshot to the row (all four fields, matched by id). The applied entry
    /// is marked restored and every newer entry for the project is deleted, so
    /// a subsequent edit forks the history instead of extending a stale branch.
    /// Corrupt entries are skipped (warning) and the next entry is tried.
    /// </summary>
    /// <returns>True when an entry was applied; false when nothing (valid) was left.</returns>
    public async Task<bool> UndoLastEditAsync(int? projectId, CancellationToken ct = default) =>
        await ApplyPendingChainAsync(projectId, ct);

    /// <summary>
    /// Walks pending entries newest-first: corrupt entries are skipped with a
    /// warning and deleted until a valid entry is applied, or none is left.
    /// </summary>
    private async Task<bool> ApplyPendingChainAsync(int? projectId, CancellationToken ct)
    {
        while (true)
        {
            var pending = await LoadPendingEntryAsync(projectId, ct);
            if (pending is null)
                return false;

            if (pending.Snapshot is null)
            {
                Warn($"Undo journal entry {pending.EntryId} has an unreadable payload and was skipped.");
                await DeleteEntriesAsync([pending.EntryId], ct);
                continue;
            }

            return await ApplyEntryCoreAsync(pending, ct);
        }
    }

    /// <summary>
    /// Loads the newest unapplied entry for the project together with the row's
    /// CURRENT values (what an undo would overwrite) and the project-scoped id of
    /// the entry, so the caller can build a redo entry. Returns null when nothing
    /// pending exists.
    /// </summary>
    internal async Task<PendingEntry?> LoadPendingEntryAsync(int? projectId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entry = await db.UndoJournal
            .AsNoTracking()
            .Where(j => j.ProjectId == projectId
                && j.OpKind == OpKindScriptRowEdit
                && !j.IsRestored)
            .OrderByDescending(j => j.Id)
            .Select(j => new { j.Id, j.PayloadJson })
            .FirstOrDefaultAsync(ct);
        if (entry is null)
            return null;

        var snapshot = TryParse(entry.PayloadJson, out var parsed) ? parsed : null;
        RowEditSnapshot? current = null;
        if (snapshot is not null)
        {
            current = await db.ScriptRows
                .AsNoTracking()
                .Where(r => r.Id == snapshot.RowId)
                .Select(r => new RowEditSnapshot(r.Text, r.Emotion, r.Speaker, r.PauseAfterMs))
                .FirstOrDefaultAsync(ct);
        }

        return new PendingEntry(entry.Id, projectId, snapshot, current);
    }

    /// <summary>One loadable undo step: its journal entry plus the snapshot it restores.</summary>
    internal sealed record PendingEntry(int EntryId, int? ProjectId, RowEditSnapshotJson? Snapshot, RowEditSnapshot? CurrentBeforeUndo);

    private async Task<bool> ApplyEntryCoreAsync(PendingEntry pending, CancellationToken ct)
    {
        var snapshot = pending.Snapshot!;
        // One transaction: restore the row, mark the entry applied, and drop
        // newer entries. ExecuteDeleteAsync runs immediately but does NOT flush
        // tracked changes, so SaveChangesAsync must come after it (the old
        // two-phase version silently lost the IsRestored flag).
        await SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var row = await db.ScriptRows.FirstOrDefaultAsync(r => r.Id == snapshot.RowId, ct);
            if (row is not null)
            {
                new RowEditSnapshot(snapshot.Text, snapshot.Emotion, snapshot.Speaker, snapshot.PauseAfterMs)
                    .ApplyTo(row);
            }

            var target = await db.UndoJournal.FirstOrDefaultAsync(j => j.Id == pending.EntryId, ct);
            if (target is not null)
                target.IsRestored = true;

            // Destructive to the redo stack: every newer entry is dropped.
            await db.UndoJournal
                .Where(j => j.ProjectId == pending.ProjectId && j.Id > pending.EntryId)
                .ExecuteDeleteAsync(ct);

            await db.SaveChangesAsync(ct);
        }, ct);

        return true;
    }

    private async Task DeleteEntriesAsync(IReadOnlyList<int> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
            return;

        await SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            await db.UndoJournal.Where(j => ids.Contains(j.Id)).ExecuteDeleteAsync(ct);
        }, ct);
    }

    private async Task<int> AppendEntryAsync(RowEditSnapshotJson snapshot, CancellationToken ct)
    {
        return await SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var entry = new UndoJournalRow
            {
                ProjectId = snapshot.ProjectId,
                OpKind = OpKindScriptRowEdit,
                PayloadJson = JsonSerializer.Serialize(snapshot, JsonOptions),
                CreatedAtUtc = DateTime.UtcNow,
                IsRestored = false,
            };
            db.UndoJournal.Add(entry);
            await db.SaveChangesAsync(ct);

            await PruneAsync(db, snapshot.ProjectId, ct);
            return entry.Id;
        }, ct);
    }

    private static async Task PruneAsync(NovelDbContext db, int? projectId, CancellationToken ct)
    {
        // Batched prune in one statement: find the id at offset MaxEntriesPerProject
        // within the newest entries, delete everything older than it.
        var cutoffIds = await db.UndoJournal
            .Where(j => j.ProjectId == projectId)
            .OrderByDescending(j => j.Id)
            .Skip(DefaultMaxEntriesPerProject)
            .Select(j => j.Id)
            .Take(1)
            .ToListAsync(ct);

        if (cutoffIds.Count == 0)
            return;

        await db.UndoJournal
            .Where(j => j.ProjectId == projectId && j.Id <= cutoffIds[0])
            .ExecuteDeleteAsync(ct);
    }

    private static bool TryParse(string payloadJson, out RowEditSnapshotJson? snapshot)
    {
        try
        {
            snapshot = JsonSerializer.Deserialize<RowEditSnapshotJson>(payloadJson, JsonOptions);
            return snapshot is not null && snapshot.RowId > 0;
        }
        catch (JsonException)
        {
            snapshot = null;
            return false;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>On-disk payload for one journal entry.</summary>
    internal sealed record RowEditSnapshotJson(
        int RowId,
        int? ProjectId,
        string Text,
        string Emotion,
        string Speaker,
        int? PauseAfterMs);
}