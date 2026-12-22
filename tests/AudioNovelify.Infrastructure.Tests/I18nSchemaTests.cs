using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

/// <summary>
/// M3 i18n schema coverage: the additive Lang/TranslationOf columns on scripts,
/// the TranslationOf index, and round-tripping of translated rows.
/// </summary>
public sealed class I18nSchemaTests
{
    private static (string Dir, DbContextOptions<NovelDbContext> Options) CreateTempDb()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-i18n-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "novel.db");
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        return (dir, options);
    }

    private static void CleanupDir(string dir)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, true);
    }

    [Fact]
    public async Task EnsureSchema_adds_lang_and_translation_of_columns_idempotently()
    {
        var (dir, options) = CreateTempDb();
        try
        {
            var factory = new SimpleDbContextFactory(options);
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            // Running twice must not fail: the columns already exist.
            await NovelDbInitializer.EnsureSchemaAsync(factory);

            await using var db = new NovelDbContext(options);
            Assert.True(await ColumnExistsAsync(db, "scripts", "Lang"));
            Assert.True(await ColumnExistsAsync(db, "scripts", "TranslationOf"));
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task EnsureSchema_adds_translation_of_index()
    {
        var (dir, options) = CreateTempDb();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(new SimpleDbContextFactory(options));

            await using var db = new NovelDbContext(options);
            var conn = db.Database.GetDbConnection();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*) FROM sqlite_master
                WHERE type = 'index' AND name = 'IX_scripts_TranslationOf';
                """;
            var count = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            Assert.Equal(1, count);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task Translated_rows_round_trip_lang_and_translation_of()
    {
        var (dir, options) = CreateTempDb();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(new SimpleDbContextFactory(options));

            await using (var db = new NovelDbContext(options))
            {
                var project = new ProjectRow { Name = "Book" };
                db.Projects.Add(project);
                await db.SaveChangesAsync();

                db.ScriptRows.AddRange(
                    new ScriptRow { ProjectId = project.Id, Speaker = "林月", Text = "啊！", Lang = null, TranslationOf = null },
                    new ScriptRow { ProjectId = project.Id, Speaker = "Lin Yue", Text = "Ah!", Lang = "en", TranslationOf = 1 });
                await db.SaveChangesAsync();
            }

            await using (var db = new NovelDbContext(options))
            {
                var rows = await db.ScriptRows.OrderBy(r => r.Id).ToListAsync();
                Assert.Equal(2, rows.Count);
                Assert.Null(rows[0].Lang);
                Assert.Null(rows[0].TranslationOf);
                Assert.Equal("en", rows[1].Lang);
                Assert.Equal(rows[0].Id, rows[1].TranslationOf);
            }
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task Legacy_scripts_table_is_migrated_with_null_i18n_columns()
    {
        var (dir, options) = CreateTempDb();
        try
        {
            var factory = new SimpleDbContextFactory(options);
            var dbPath = Path.Combine(dir, "novel.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE "scripts" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "ProjectId" INTEGER NULL,
                        "Speaker" TEXT NOT NULL,
                        "Text" TEXT NOT NULL,
                        "Emotion" TEXT NOT NULL,
                        "Intensity" REAL NOT NULL,
                        "Instruct" TEXT NOT NULL,
                        "Status" TEXT NOT NULL,
                        "PauseAfterMs" INTEGER NULL
                    );
                    INSERT INTO "scripts" ("Speaker", "Text", "Emotion", "Intensity", "Instruct", "Status", "PauseAfterMs")
                    VALUES ('ELENA', 'Hello', 'neutral', 0.3, 'Calm.', 'pending', NULL);
                    """;
                await cmd.ExecuteNonQueryAsync();
            }
            SqliteConnection.ClearAllPools();

            await NovelDbInitializer.EnsureSchemaAsync(factory);
            SqliteConnection.ClearAllPools();

            await using var db = new NovelDbContext(options);
            var rows = await db.ScriptRows.ToListAsync();
            var row = Assert.Single(rows);
            Assert.Equal("Hello", row.Text);
            Assert.Null(row.Lang);
            Assert.Null(row.TranslationOf);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    private static async Task<bool> ColumnExistsAsync(NovelDbContext db, string table, string column)
    {
        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}';";
        var count = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        return count == 1;
    }
}