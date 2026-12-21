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
}
