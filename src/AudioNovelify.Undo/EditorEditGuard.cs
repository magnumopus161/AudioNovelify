using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Undo;

/// <summary>
/// Tiny wrapper around the edit calls the editor UI will make (set row text,
/// emotion, speaker, pause). Every edit through the guard is auto-journaled,
/// so no UI call site can forget to snapshot.
/// </summary>
/// <remarks>
/// Pure-ish by design: the guard takes a row accessor (reads the current
/// snapshot of one row) and a writer delegate (applies one edit), and knows
/// nothing about databases, Reactor, or the editor component. Unit tests can
/// pass in-memory accessors and writers; the production wiring routes through
/// <see cref="UndoRedoService"/>. Exactly one journal entry is written per
/// field change: the guard journals the pre-edit snapshot ONCE (via the
/// service's journal-then-apply edit) and then runs the writer, never once
/// per individual field.
/// </remarks>
public sealed class EditorEditGuard
{
    private readonly Func<int, CancellationToken, Task<RowEditSnapshot?>> _readSnapshot;
    private readonly Func<int, RowEditSnapshot, CancellationToken, Task<bool>> _writeSnapshot;
    private readonly Func<int?, int, Func<CancellationToken, Task>, CancellationToken, Task<bool>> _editAsync;

    /// <summary>
    /// Builds a guard over explicit delegates (the unit-test seam).
    /// </summary>
    /// <param name="readSnapshot">Reads the row's current snapshot (null when the row is gone).</param>
    /// <param name="writeSnapshot">Applies a snapshot to the row; false when the row is gone.</param>
    /// <param name="editAsync">
    /// Journal-then-apply edit: journals <paramref name="rowId"/>'s current values
    /// then runs <c>apply</c>. Returning false means the edit was refused (row gone).
    /// </param>
    public EditorEditGuard(
        Func<int, CancellationToken, Task<RowEditSnapshot?>> readSnapshot,
        Func<int, RowEditSnapshot, CancellationToken, Task<bool>> writeSnapshot,
        Func<int?, int, Func<CancellationToken, Task>, CancellationToken, Task<bool>> editAsync)
    {
        ArgumentNullException.ThrowIfNull(readSnapshot);
        ArgumentNullException.ThrowIfNull(writeSnapshot);
        ArgumentNullException.ThrowIfNull(editAsync);
        _readSnapshot = readSnapshot;
        _writeSnapshot = writeSnapshot;
        _editAsync = editAsync;
    }

    /// <summary>
    /// Builds a guard whose edits route through an <see cref="UndoRedoService"/>:
    /// reads and writes hit the project database, and each edit is journaled by
    /// the service before the write runs.
    /// </summary>
    public EditorEditGuard(UndoRedoService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _readSnapshot = async (rowId, ct) =>
        {
            await using var db = await service.DbFactory.CreateDbContextAsync(ct);
            return await db.ScriptRows
                .AsNoTracking()
                .Where(r => r.Id == rowId)
                .Select(r => new RowEditSnapshot(r.Text, r.Emotion, r.Speaker, r.PauseAfterMs))
                .FirstOrDefaultAsync(ct);
        };
        _writeSnapshot = (rowId, snapshot, ct) =>
            service.WriteSnapshotPublicAsync(rowId, snapshot, ct);
        _editAsync = (pid, rowId, apply, ct) => service.EditAsync(pid, rowId, apply, ct);
    }

    /// <summary>
    /// Changes one row's text, journaling the pre-edit values exactly once.
    /// </summary>
    /// <returns>True when the edit was applied and journaled.</returns>
    public Task<bool> SetTextAsync(int? projectId, int rowId, string text, CancellationToken ct = default) =>
        EditFieldAsync(projectId, rowId, s => s with { Text = text }, ct);

    /// <summary>Changes one row's emotion, journaling the pre-edit values exactly once.</summary>
    public Task<bool> SetEmotionAsync(int? projectId, int rowId, string emotion, CancellationToken ct = default) =>
        EditFieldAsync(projectId, rowId, s => s with { Emotion = emotion }, ct);

    /// <summary>Changes one row's speaker, journaling the pre-edit values exactly once.</summary>
    public Task<bool> SetSpeakerAsync(int? projectId, int rowId, string speaker, CancellationToken ct = default) =>
        EditFieldAsync(projectId, rowId, s => s with { Speaker = speaker }, ct);

    /// <summary>Changes one row's pause-after, journaling the pre-edit values exactly once.</summary>
    public Task<bool> SetPauseAfterMsAsync(int? projectId, int rowId, int? pauseAfterMs, CancellationToken ct = default) =>
        EditFieldAsync(projectId, rowId, s => s with { PauseAfterMs = pauseAfterMs }, ct);

    /// <summary>
    /// Applies a combined multi-field change as ONE journal entry: one undo step
    /// restores all fields at once.
    /// </summary>
    public Task<bool> ApplyAsync(
        int? projectId,
        int rowId,
        Func<RowEditSnapshot, RowEditSnapshot> transform,
        CancellationToken ct = default) =>
        EditFieldAsync(projectId, rowId, transform, ct);

    private async Task<bool> EditFieldAsync(
        int? projectId,
        int rowId,
        Func<RowEditSnapshot, RowEditSnapshot> transform,
        CancellationToken ct)
    {
        if (rowId <= 0)
            throw new ArgumentOutOfRangeException(nameof(rowId), rowId, "Row id must be positive.");
        ArgumentNullException.ThrowIfNull(transform);

        return await _editAsync(projectId, rowId, async innerCt =>
        {
            var current = await _readSnapshot(rowId, innerCt);
            if (current is null)
                return; // Row vanished mid-edit; the journal refused it, skip the write.
            await _writeSnapshot(rowId, transform(current), innerCt);
        }, ct);
    }
}