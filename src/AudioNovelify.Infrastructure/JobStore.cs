using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure;

public sealed class JobStore
{
    private readonly NovelDbContext? _db;
    private readonly IDbContextFactory<NovelDbContext>? _factory;

    public JobStore(NovelDbContext db) => _db = db;

    public JobStore(IDbContextFactory<NovelDbContext> factory) => _factory = factory;

    public async Task<int> ResetStuckGeneratingAsync(CancellationToken ct = default)
    {
        if (_factory is not null)
        {
            await using var db = await _factory.CreateDbContextAsync(ct);
            return await ResetCoreAsync(db, ct);
        }

        return await ResetCoreAsync(_db!, ct);
    }

    private static async Task<int> ResetCoreAsync(NovelDbContext db, CancellationToken ct)
    {
        var stuck = await db.ScriptRows.Where(r => r.Status == "generating").ToListAsync(ct);
        foreach (var row in stuck)
            row.Status = "pending";
        await db.SaveChangesAsync(ct);
        return stuck.Count;
    }
}
