using System.Collections.Concurrent;
using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Undo;

/// <summary>
/// Ctrl+Z-shaped editor facade over <see cref="UndoJournalStore"/>: snapshot/restore
/// for script row edits (text, emotion, speaker, pause-after). The UI
/// (EditorComponent) talks to this; the store owns the durable journal table.
/// </summary>
/// <remarks>
/// Semantics (standard linear undo):
/// <list type="bullet">
/// <item><see cref="UndoAsync"/> pops the newest unapplied journal entry for the
/// project and re-applies its snapshot to the row (all four fields, matched by
/// row id). Applied entries are marked restored and newer entries are deleted,
/// so a new edit after an undo forks the history.</item>
/// <item><see cref="RedoAsync"/> replays the edit that was just undone: the row's
/// pre-undo values are captured in memory at undo time, and Redo re-applies them.
/// The redo stack is session-scoped (redo across app restarts is out of scope
/// for the M0 editor layer) and is cleared by any new <see cref="EditAsync"/>.</item>
/// <item>Every edit goes through <see cref="EditAsync"/>, which journals the row's
/// CURRENT database values BEFORE the caller's writer runs, so restore values are
/// exact even if in-memory UI state drifted.</item>
/// </list>
/// </remarks>
public sealed class UndoRedoService
{
    private readonly UndoJournalStore _journal;
    private readonly IDbContextFactory<NovelDbContext> _dbFactory;

    /// <summary>Database factory, shared with the editor guard's snapshot reads.</summary>
    internal IDbContextFactory<NovelDbContext> DbFactory => _dbFactory;

    // Redo stacks, one per project: (rowId, pre-undo row snapshot). Newest undone edit first.
    private readonly ConcurrentDictionary<int, Stack<(int RowId, RowEditSnapshot Snapshot)>> _redoStacks = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public UndoRedoService(IDbContextFactory<NovelDbContext> dbFactory)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        _dbFactory = dbFactory;
        _journal = new UndoJournalStore(dbFactory);
    }

    /// <summary>Builds the service over a shared store (e.g. with a custom WarnSink).</summary>
    public UndoRedoService(UndoJournalStore journal, IDbContextFactory<NovelDbContext> dbFactory)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(dbFactory);
        _journal = journal;
        _dbFactory = dbFactory;
    }

    /// <summary>Optional warning sink forwarded to the journal store's corrupt-entry warnings.</summary>
    public Action<string>? WarnSink
    {
        get => _journal.WarnSink;
        set => _journal.WarnSink = value;
    }

    /// <summary>Whether an undo is available for this project (the durable journal has entries).</summary>
    public Task<bool> CanUndoAsync(int? projectId, CancellationToken ct = default) =>
        _journal.CanUndoAsync(projectId, ct);

    /// <summary>Whether any project has a redo available in this session.</summary>
    public bool CanRedo => _redoStacks.Values.Any(s => s.Count > 0);

    /// <summary>Whether a redo is available in this session for one project.</summary>
    public bool CanRedoFor(int? projectId) => RedoStack(projectId).Count > 0;

    private Stack<(int RowId, RowEditSnapshot Snapshot)> RedoStack(int? projectId) =>
        _redoStacks.GetOrAdd(projectId ?? 0, _ => new());

    /// <summary>
    /// Journals the row's current values, then runs <paramref name="apply"/> (the
    /// UI's edit writer). Every edit through this path is undoable.
    /// </summary>
    /// <returns>
    /// True when the edit ran and was journaled; false when the row no longer
    /// exists (nothing to journal, and the edit is refused so the journal can
    /// never silently miss an edit).
    /// </returns>
    public async Task<bool> EditAsync(
        int? projectId,
        int rowId,
        Func<CancellationToken, Task> apply,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(apply);
        if (rowId <= 0)
            throw new ArgumentOutOfRangeException(nameof(rowId), rowId, "Row id must be positive.");

        await _gate.WaitAsync(ct);
        try
        {
            var journaled = await _journal.JournalBeforeEditAsync(rowId, projectId, ct);
            if (journaled is null)
                return false;

            await apply(ct);
            RedoStack(projectId).Clear(); // A fresh edit forks history: redo no longer applies.
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Pops the latest journal entry for the project and applies it back, restoring
    /// the row's text/emotion/speaker/pause to the values held before the newest
    /// edit. The pre-undo values are pushed onto the session redo stack.
    /// </summary>
    /// <returns>True when a journal entry was applied.</returns>
    public async Task<bool> UndoAsync(int? projectId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var pending = await _journal.LoadPendingEntryAsync(projectId, ct);
            if (pending?.Snapshot is null)
                return false;

            // Capture the pre-undo (edited) values BEFORE the restore overwrites them.
            var beforeUndo = pending.CurrentBeforeUndo;

            var restored = await _journal.UndoLastEditAsync(projectId, ct);
            if (restored && beforeUndo is not null)
                RedoStack(projectId).Push((pending.Snapshot.RowId, beforeUndo));

            return restored;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Re-applies the state that existed before the most recent undo (session-scoped).
    /// No-op when the redo stack is empty.
    /// </summary>
    /// <returns>True when a redo was applied.</returns>
    public async Task<bool> RedoAsync(int? projectId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var stack = RedoStack(projectId);
            if (stack.Count == 0)
                return false;

            var (rowId, snapshot) = stack.Peek();
            // Journal first so the redone edit can be undone again.
            await _journal.JournalBeforeEditAsync(rowId, projectId, ct);
            var applied = await WriteSnapshotAsync(rowId, snapshot, ct);
            if (applied)
                stack.Pop();
            return applied;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> WriteSnapshotAsync(int rowId, RowEditSnapshot snapshot, CancellationToken ct)
    {
        return await SqliteStorageHelper.ExecuteWriteAsync(_dbFactory, async db =>
        {
            var row = await db.ScriptRows.FirstOrDefaultAsync(r => r.Id == rowId, ct);
            if (row is null)
                return false;
            snapshot.ApplyTo(row);
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
    }

    // --- Internals shared with EditorEditGuard (same assembly) ---

    internal UndoJournalStore Journal => _journal;

    internal Task<bool> WriteSnapshotPublicAsync(
        int rowId,
        RowEditSnapshot snapshot,
        CancellationToken ct) =>
        WriteSnapshotAsync(rowId, snapshot, ct);
}