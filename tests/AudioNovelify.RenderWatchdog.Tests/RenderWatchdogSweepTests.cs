using AudioNovelify.Infrastructure;
using AudioNovelify.RenderWatchdog;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.RenderWatchdog.Tests;

public sealed class RenderWatchdogSweepTests
{
    private static (string Dir, SimpleDbContextFactory Factory) CreateTempDbFactory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-watchdog-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "novel.db");
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        return (dir, new SimpleDbContextFactory(options));
    }

    private static void Cleanup(string dir)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, true);
    }

    private static async Task<int> InsertChunkAsync(
        SimpleDbContextFactory factory, string text, string status, DateTime? startedAtUtc)
    {
        await using var db = factory.CreateDbContext();
        var row = new ScriptRow
        {
            Text = text,
            Speaker = "ELENA",
            Status = status,
            StartedAtUtc = startedAtUtc,
            Instruct = "",
        };
        db.ScriptRows.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static async Task<(string Status, string? StartedAtUtc, string Instruct)> ReadAsync(
        SimpleDbContextFactory factory, int id)
    {
        await using var db = factory.CreateDbContext();
        var row = await db.ScriptRows.AsNoTracking().SingleAsync(r => r.Id == id);
        return (row.Status, row.StartedAtUtc?.ToString("O"), row.Instruct);
    }

    [Fact]
    public async Task Sweep_flags_overdue_generating_rows_as_error_and_keeps_instruct()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);

            // 600 chars -> expected 50 s -> threshold 500 s. Lease 20 minutes ago: far overdue.
            var longText = new string('x', 600);
            var overdueId = await InsertChunkAsync(
                factory, longText, "generating", DateTime.UtcNow.AddMinutes(-20));

            var watchdog = new RenderWatchdog(factory);
            var findings = await watchdog.SweepAsync();

            var finding = Assert.Single(findings);
            Assert.Equal(overdueId, finding.RowId);
            Assert.Equal(TimeSpan.FromSeconds(500), finding.Expected);

            var (status, started, instruct) = await ReadAsync(factory, overdueId);
            Assert.Equal("error", status);
            Assert.Null(started);
            Assert.Equal("", instruct);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task ReleaseOrphaned_returns_every_generating_row_to_pending()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var stuck = await InsertChunkAsync(factory, "hi", "generating", DateTime.UtcNow);
            var done = await InsertChunkAsync(factory, "hi", "done", null);

            Assert.Equal(1, await new RenderWatchdog(factory).ReleaseOrphanedAsync());

            Assert.Equal("pending", (await ReadAsync(factory, stuck)).Status);
            Assert.Equal("done", (await ReadAsync(factory, done)).Status);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Sweep_leaves_fresh_generating_rows_alone()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);

            var text = new string('x', 600); // threshold 500 s
            var freshId = await InsertChunkAsync(
                factory, text, "generating", DateTime.UtcNow.AddSeconds(-30));
            var noLeaseId = await InsertChunkAsync(
                factory, text, "generating", null);
            var doneId = await InsertChunkAsync(
                factory, text, "done", DateTime.UtcNow.AddMinutes(-60));

            var watchdog = new RenderWatchdog(factory);
            var findings = await watchdog.SweepAsync();

            Assert.Empty(findings);
            Assert.Equal("generating", (await ReadAsync(factory, freshId)).Status);
            Assert.Equal("generating", (await ReadAsync(factory, noLeaseId)).Status);
            Assert.Equal("done", (await ReadAsync(factory, doneId)).Status);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Sweep_applies_the_text_length_threshold_per_row()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);

            // Tiny chunk: threshold = 2-minute floor. Leased 3 minutes ago: overdue.
            var tinyId = await InsertChunkAsync(
                factory, "hi", "generating", DateTime.UtcNow.AddMinutes(-3));
            // Same lease but a huge chunk (6-hour cap): NOT overdue.
            var hugeId = await InsertChunkAsync(
                factory, new string('y', 5_000_000), "generating", DateTime.UtcNow.AddMinutes(-3));

            var watchdog = new RenderWatchdog(factory);
            var findings = await watchdog.SweepAsync();

            var finding = Assert.Single(findings);
            Assert.Equal(tinyId, finding.RowId);
            Assert.Equal(RenderWatchdogThreshold.Minimum, finding.Expected);

            Assert.Equal("error", (await ReadAsync(factory, tinyId)).Status);
            Assert.Equal("generating", (await ReadAsync(factory, hugeId)).Status);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Sweep_is_idempotent_and_preserves_other_rows()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);

            var id = await InsertChunkAsync(
                factory, new string('x', 600), "generating", DateTime.UtcNow.AddMinutes(-20));
            var otherId = await InsertChunkAsync(
                factory, new string('x', 600), "pending", null);

            var watchdog = new RenderWatchdog(factory);
            Assert.Single(await watchdog.SweepAsync());
            Assert.Empty(await watchdog.SweepAsync()); // second sweep finds nothing
            Assert.Empty(await watchdog.SweepAsync());

            Assert.Equal("error", (await ReadAsync(factory, id)).Status);
            Assert.Equal("pending", (await ReadAsync(factory, otherId)).Status);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}