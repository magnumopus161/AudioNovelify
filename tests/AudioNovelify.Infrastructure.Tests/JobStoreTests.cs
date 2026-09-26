using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

public sealed class JobStoreTests : IDisposable
{
    private readonly string _temp =
        Path.Combine(Path.GetTempPath(), "an-job-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _dbPath;

    private sealed class TempFactory(DbContextOptions<NovelDbContext> options)
        : IDbContextFactory<NovelDbContext>
    {
        public NovelDbContext CreateDbContext() => new(options);
    }

    public JobStoreTests()
    {
        Directory.CreateDirectory(_temp);
        _dbPath = Path.Combine(_temp, "job.db");
        using (var seed = NewContext())
        {
            seed.Database.EnsureCreated();
            seed.ScriptRows.AddRange(
                new ScriptRow { Speaker = "A", Text = "x", Status = "generating" },
                new ScriptRow { Speaker = "B", Text = "y", Status = "done" });
            seed.SaveChanges();
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_temp, true); } catch { }
    }

    private NovelDbContext NewContext() => new(
        new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    [Fact]
    public async Task ResetStuckGenerating_returns_pending_count()
    {
        var store = new JobStore(new TempFactory(
            new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite($"Data Source={_dbPath}").Options));

        Assert.Equal(1, await store.ResetStuckGeneratingAsync());

        using var db = NewContext();
        Assert.Equal("pending", db.ScriptRows.First(r => r.Speaker == "A").Status);
        Assert.Equal("done", db.ScriptRows.First(r => r.Speaker == "B").Status);
    }
}
