using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure;

public sealed class JobStore(IDbContextFactory<NovelDbContext> dbFactory)
{
    public async Task<int> ResetStuckGeneratingAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var stuck = await db.ScriptRows.Where(r => r.Status == "generating").ToListAsync(ct);
        foreach (var row in stuck)
            row.Status = "pending";
        await db.SaveChangesAsync(ct);
        return stuck.Count;
    }
}
