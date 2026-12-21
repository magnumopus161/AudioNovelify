using AudioNovelify.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

public sealed class SchemaMigrationTests
{
    private static (string Dir, SimpleDbContextFactory Factory) CreateTempDbFactory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-schema-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "novel.db");
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        return (dir, new SimpleDbContextFactory(options));
    }

    private static void CleanupDir(string dir)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, true);
    }

    private static async Task<List<string>> GetTableNamesAsync(SimpleDbContextFactory factory)
    {
        await using var db = factory.CreateDbContext();
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await db.Database.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name;";
        await using var reader = await cmd.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync())
            names.Add(reader.GetString(0));
        await db.Database.CloseConnectionAsync();
        return names;
    }

    private static async Task<HashSet<string>> GetColumnNamesAsync(SimpleDbContextFactory factory, string table)
    {
        await using var db = factory.CreateDbContext();
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await db.Database.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table}\");";
        await using var reader = await cmd.ExecuteReaderAsync();
        var ordinal = reader.GetOrdinal("name");
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync())
            cols.Add(reader.GetString(ordinal));
        await db.Database.CloseConnectionAsync();
        return cols;
    }

    [Fact]
    public async Task EnsureSchemaAsync_is_idempotent_and_creates_M0_tables()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            // First run: fresh schema.
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var tablesAfterFirst = await GetTableNamesAsync(factory);

            // Second run: must not throw and must leave the same table set.
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var tablesAfterSecond = await GetTableNamesAsync(factory);

            Assert.Equal(tablesAfterFirst, tablesAfterSecond);
            Assert.Contains("takes", tablesAfterSecond);
            Assert.Contains("undo_journal", tablesAfterSecond);
            Assert.Contains("pipeline_runs", tablesAfterSecond);
            Assert.Contains("pipeline_stages", tablesAfterSecond);
            Assert.Contains("series", tablesAfterSecond);
            Assert.Contains("series_characters", tablesAfterSecond);

            // New columns exist and are additive.
            var scriptCols = await GetColumnNamesAsync(factory, "scripts");
            Assert.Contains("ChapterIndex", scriptCols);
            Assert.Contains("StartedAtUtc", scriptCols);

            var projectCols = await GetColumnNamesAsync(factory, "projects");
            Assert.Contains("SeriesId", projectCols);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task Migration_upgrades_legacy_schema_without_losing_rows()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            // Build a legacy-schema database by hand (pre-M0: no ChapterIndex/SeriesId, no
            // new tables), with existing data.
            var dbPath = Path.Combine(dir, "novel.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                foreach (var sql in new[]
                {
                    """
                    CREATE TABLE "projects" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "Name" TEXT NOT NULL,
                        "Description" TEXT NOT NULL,
                        "SourceText" TEXT NOT NULL,
                        "CreatedAtUtc" TEXT NOT NULL,
                        "UpdatedAtUtc" TEXT NOT NULL
                    );
                    """,
                    """
                    CREATE TABLE "characters" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "ProjectId" INTEGER NOT NULL,
                        "Name" TEXT NOT NULL,
                        "Voice" TEXT NOT NULL,
                        "AliasOf" TEXT NOT NULL,
                        "PersonaDescription" TEXT NOT NULL,
                        "SampleText" TEXT NOT NULL,
                        "ReferenceWavPath" TEXT NOT NULL,
                        "Notes" TEXT NOT NULL
                    );
                    """,
                    """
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
                    """,
                    """
                    INSERT INTO "projects" ("Name","Description","SourceText","CreatedAtUtc","UpdatedAtUtc")
                    VALUES ('Legacy Book','old','text','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z');
                    """,
                    """
                    INSERT INTO "scripts" ("ProjectId","Speaker","Text","Emotion","Intensity","Instruct","Status","PauseAfterMs")
                    VALUES (1,'NARRATOR','Once upon a time.','neutral',0.3,'Calm.','done',500);
                    """,
                })
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
                    await cmd.ExecuteNonQueryAsync();
                }
            }

            SqliteConnection.ClearAllPools();
            var options = new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;
            var legacyFactory = new SimpleDbContextFactory(options);

            await NovelDbInitializer.EnsureSchemaAsync(legacyFactory);

            // Legacy data survives.
            await using (var db = legacyFactory.CreateDbContext())
            {
                var row = await db.ScriptRows.SingleAsync();
                Assert.Equal("Once upon a time.", row.Text);
                Assert.Equal("done", row.Status);
                Assert.Null(row.ChapterIndex);

                var project = await db.Projects.SingleAsync();
                Assert.Null(project.SeriesId);
            }

            // New tables exist after upgrade.
            var tables = await GetTableNamesAsync(legacyFactory);
            Assert.Contains("takes", tables);
            Assert.Contains("undo_journal", tables);
            Assert.Contains("pipeline_runs", tables);
            Assert.Contains("pipeline_stages", tables);
            Assert.Contains("series", tables);
            Assert.Contains("series_characters", tables);

            // Idempotent on the upgraded database too.
            await NovelDbInitializer.EnsureSchemaAsync(legacyFactory);
            Assert.Equal(tables, await GetTableNamesAsync(legacyFactory));
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task New_tables_support_round_trip_through_ef()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);

            await using (var db = factory.CreateDbContext())
            {
                db.Takes.Add(new TakeRow
                {
                    ChunkHash = "hash-a",
                    VoiceParamsHash = "voice-b",
                    WavPath = @"C:\wav\chunk_0001.wav",
                    IsActive = true,
                });
                db.UndoJournal.Add(new UndoJournalRow
                {
                    ProjectId = 1,
                    OpKind = "annotate",
                    PayloadJson = "{\"rows\":[]}",
                });

                var series = new SeriesRow { Name = "Trilogy" };
                series.Characters.Add(new SeriesCharacterRow
                {
                    Name = "ELENA",
                    VisualDescription = "young mage, silver hair",
                    VoiceJson = "{\"voice\":\"Bella\"}",
                });
                db.Series.Add(series);

                var run = new PipelineRunRow { ProjectId = 1, Status = "pending" };
                run.Stages.Add(new PipelineStageRow { Stage = "tts", Status = "pending" });
                db.PipelineRuns.Add(run);

                await db.SaveChangesAsync();
            }

            await using (var db = factory.CreateDbContext())
            {
                var take = await db.Takes.SingleAsync();
                Assert.Equal("hash-a", take.ChunkHash);
                Assert.True(take.IsActive);

                var undo = await db.UndoJournal.SingleAsync();
                Assert.Equal("annotate", undo.OpKind);
                Assert.False(undo.IsRestored);

                var s = await db.Series.Include(x => x.Characters).SingleAsync();
                Assert.Equal("ELENA", s.Characters.Single().Name);

                var r = await db.PipelineRuns.Include(x => x.Stages).SingleAsync();
                Assert.Equal("tts", r.Stages.Single().Stage);
            }
        }
        finally
        {
            CleanupDir(dir);
        }
    }
}