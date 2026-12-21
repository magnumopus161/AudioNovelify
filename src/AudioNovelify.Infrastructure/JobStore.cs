using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure;

public sealed class JobStore
{
    /// <summary>
    /// Rows still marked "generating" older than this are treated as stale (worker died mid-render).
    /// </summary>
    public static readonly TimeSpan StaleGeneratingAge = TimeSpan.FromMinutes(15);

    private readonly NovelDbContext? _db;
    private readonly IDbContextFactory<NovelDbContext>? _factory;

    public JobStore(NovelDbContext db) => _db = db;

    public JobStore(IDbContextFactory<NovelDbContext> factory) => _factory = factory;

    public async Task<int> ResetStuckGeneratingAsync(CancellationToken ct = default)
    {
        if (_factory is not null)
            return await SqliteStorageHelper.ExecuteWriteAsync(_factory, db => ResetCoreAsync(db, ct), ct);

        return await ResetCoreAsync(_db!, ct);
    }

    /// <summary>
    /// Stamps the given rows as actively generating. Called by render workers when they claim a
    /// row; <c>StartedAtUtc</c> is set so <see cref="ResetStuckGeneratingAsync"/> can distinguish
    /// live work from rows stranded by a crashed worker.
    /// </summary>
    public Task MarkGeneratingAsync(IReadOnlyList<int> rowIds, CancellationToken ct = default)
    {
        if (_factory is not null)
            return SqliteStorageHelper.ExecuteWriteAsync(_factory, db => MarkCoreAsync(db, rowIds, ct), ct);

        return MarkCoreAsync(_db!, rowIds, ct);
    }

    private static async Task MarkCoreAsync(NovelDbContext db, IReadOnlyList<int> rowIds, CancellationToken ct)
    {
        if (rowIds.Count == 0)
            return;

        var now = DateTime.UtcNow;
        var rows = await db.ScriptRows.Where(r => rowIds.Contains(r.Id)).ToListAsync(ct);
        foreach (var row in rows)
        {
            row.Status = "generating";
            row.StartedAtUtc = now;
        }

        await db.SaveChangesAsync(ct);
    }

    private static async Task<int> ResetCoreAsync(NovelDbContext db, CancellationToken ct)
    {
        // Only reset rows that a worker can no longer own: those that never entered a render
        // pass (null StartedAtUtc) or were claimed longer ago than StaleGeneratingAge.
        // A single conditional UPDATE keeps the reset atomic and avoids touching live workers'
        // rows.
        var cutoff = DateTime.UtcNow.Add(-StaleGeneratingAge);
        var reset = await db.ScriptRows
            .Where(r => r.Status == "generating"
                && (r.StartedAtUtc == null || r.StartedAtUtc < cutoff))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, "pending")
                .SetProperty(r => r.StartedAtUtc, (DateTime?)null), ct);

        // ExecuteUpdateAsync bypasses the change tracker: tracked copies of the same rows
        // (same context instance) would still report the old status, so drop them before
        // returning so callers reading through this context see the committed state.
        db.ChangeTracker.Clear();
        return reset;
    }

    // ---- Per-chapter annotation checkpoint helpers (M0 backbone) ----
    // Thin wrappers over ProjectStore chapter APIs for callers that hold a JobStore (the
    // render/annotation worker side), so the resume API does not require constructing a
    // separate store.

    /// <summary>
    /// First chapter (0-based) among <paramref name="expectedChapters"/> that has no script
    /// rows, or null when all are present. Delegates to
    /// <see cref="ProjectStore.GetNextChapterToAnnotateAsync"/>.
    /// </summary>
    public async Task<int?> GetNextChapterToAnnotateAsync(
        int projectId,
        int expectedChapters,
        CancellationToken ct = default)
    {
        var store = CreateStore();
        return await store.GetNextChapterToAnnotateAsync(projectId, expectedChapters, ct);
    }

    /// <summary>
    /// Appends one chapter's annotated rows (checkpoint write). Delegates to
    /// <see cref="ProjectStore.InsertChapterScriptAsync"/>.
    /// </summary>
    public Task<IReadOnlyList<ScriptRow>> InsertChapterScriptAsync(
        int projectId,
        int chapterIndex,
        IReadOnlyList<AudioNovelify.Core.ScriptChunk> chunks,
        CancellationToken ct = default)
    {
        var store = CreateStore();
        return store.InsertChapterScriptAsync(projectId, chapterIndex, chunks, ct);
    }

    /// <summary>
    /// Replaces one chapter's rows (checkpoint re-annotation). Delegates to
    /// <see cref="ProjectStore.ReplaceChapterScriptAsync"/>.
    /// </summary>
    public Task<IReadOnlyList<ScriptRow>> ReplaceChapterScriptAsync(
        int projectId,
        int chapterIndex,
        IReadOnlyList<AudioNovelify.Core.ScriptChunk> chunks,
        CancellationToken ct = default)
    {
        var store = CreateStore();
        return store.ReplaceChapterScriptAsync(projectId, chapterIndex, chunks, ct);
    }

    private ProjectStore CreateStore() => _factory is not null
        ? new ProjectStore(_factory)
        // Single-context mode: wrap the shared context in a one-off factory so the store's
        // write-retry helper still owns a disposable context.
        : new ProjectStore(new SingleContextFactory(_db!));

    private sealed class SingleContextFactory(NovelDbContext db) : IDbContextFactory<NovelDbContext>
    {
        public NovelDbContext CreateDbContext() => db;
    }
}
