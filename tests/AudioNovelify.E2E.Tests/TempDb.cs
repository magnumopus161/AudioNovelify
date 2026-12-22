using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// Builds an isolated file-backed SQLite database per test: fresh schema via
/// <see cref="NovelDbInitializer.EnsureSchemaAsync"/> and a real
/// <see cref="IDbContextFactory{NovelDbContext}"/> the stores accept.
/// </summary>
internal static class TempDb
{
    public sealed record Handle(string DbPath, IDbContextFactory<NovelDbContext> Factory);

    public static async Task<Handle> CreateAsync(string testName)
    {
        var dir = Path.Combine(Path.GetTempPath(), "AudioNovelifyE2E", testName, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "novel.db");

        var options = SqliteStorageHelper.CreateDbOptions(dbPath);
        var factory = new SimpleDbContextFactory(options);

        await using (var db = factory.CreateDbContext())
        {
            await NovelDbInitializer.EnsureSchemaAsync(db);
        }

        return new Handle(dbPath, factory);
    }
}