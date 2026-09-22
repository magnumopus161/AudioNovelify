using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

public sealed class JobStoreTests
{
    [Fact]
    public async Task ResetStuckGenerating_returns_pending_count()
    {
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var db = new NovelDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        db.ScriptRows.AddRange(
            new ScriptRow { Speaker = "A", Text = "x", Status = "generating" },
            new ScriptRow { Speaker = "B", Text = "y", Status = "done" });
        await db.SaveChangesAsync();

        var store = new JobStore(db);
        Assert.Equal(1, await store.ResetStuckGeneratingAsync());
        Assert.Equal("pending", db.ScriptRows.First(r => r.Speaker == "A").Status);
    }
}
