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

    [Fact]
    public async Task ResetStuckGenerating_leaves_recently_claimed_rows_alone()
    {
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var db = new NovelDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();

        var stale = new ScriptRow
        {
            Speaker = "STALE",
            Text = "old claim",
            Status = "generating",
            StartedAtUtc = DateTime.UtcNow.AddMinutes(-30),
        };
        var live = new ScriptRow
        {
            Speaker = "LIVE",
            Text = "fresh claim",
            Status = "generating",
            StartedAtUtc = DateTime.UtcNow,
        };
        var legacyNullStamp = new ScriptRow
        {
            Speaker = "LEGACY",
            Text = "claimed before the column existed",
            Status = "generating",
        };
        db.ScriptRows.AddRange(stale, live, legacyNullStamp);
        await db.SaveChangesAsync();

        var store = new JobStore(db);
        var reset = await store.ResetStuckGeneratingAsync();

        Assert.Equal(2, reset);

        // ResetStuckGenerating uses a bulk UPDATE, which bypasses the change tracker;
        // re-read from the database to verify the committed state.
        db.ChangeTracker.Clear();
        var staleRow = await db.ScriptRows.FirstAsync(r => r.Speaker == "STALE");
        var liveRow = await db.ScriptRows.FirstAsync(r => r.Speaker == "LIVE");
        var legacyRow = await db.ScriptRows.FirstAsync(r => r.Speaker == "LEGACY");
        Assert.Equal("pending", staleRow.Status);
        Assert.Equal("generating", liveRow.Status);
        Assert.Equal("pending", legacyRow.Status);
        Assert.Null(staleRow.StartedAtUtc);
        Assert.NotNull(liveRow.StartedAtUtc);
    }

    [Fact]
    public async Task MarkGenerating_stamps_rows_as_generating()
    {
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var db = new NovelDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        db.ScriptRows.AddRange(
            new ScriptRow { Speaker = "A", Text = "x" },
            new ScriptRow { Speaker = "B", Text = "y" });
        await db.SaveChangesAsync();

        var store = new JobStore(db);
        await store.MarkGeneratingAsync([db.ScriptRows.First(r => r.Speaker == "A").Id]);

        var a = db.ScriptRows.First(r => r.Speaker == "A");
        var b = db.ScriptRows.First(r => r.Speaker == "B");
        Assert.Equal("generating", a.Status);
        Assert.NotNull(a.StartedAtUtc);
        Assert.Equal("pending", b.Status);
        Assert.Null(b.StartedAtUtc);

        // A freshly claimed row is protected from stuck-row recovery.
        Assert.Equal(0, await store.ResetStuckGeneratingAsync());
        Assert.Equal("generating", a.Status);
    }
}