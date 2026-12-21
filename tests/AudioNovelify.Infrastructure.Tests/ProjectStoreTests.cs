using System.Diagnostics;
using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

public sealed class ProjectStoreTests
{
    private static (string Dir, SimpleDbContextFactory Factory) CreateTempDbFactory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-proj-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "novel.db");
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        return (dir, new SimpleDbContextFactory(options));
    }

    private static (string Dir, SimpleDbContextFactory Factory) CreateTempDbFactoryWithOptions(bool pooling = false)
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-proj-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "novel.db");
        return (dir, new SimpleDbContextFactory(SqliteStorageHelper.CreateDbOptions(dbPath, pooling)));
    }

    private static void CleanupDir(string dir)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }

            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Projects_isolate_scripts_and_characters_across_projects()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);

            var p1 = await store.CreateProjectAsync("Book One", "Fantasy");
            var p2 = await store.CreateProjectAsync("Book Two", "Sci-Fi");

            await store.ReplaceScriptAsync(p1.Id, new[]
            {
                new ScriptChunk(0, "NARRATOR", "Once upon a time.", "neutral", 0.3, "Calm.", "pending"),
                new ScriptChunk(1, "ELENA", "Watch out!", "fear", 0.8, "Urgent.", "pending"),
            }, "Once upon a time. Watch out!");

            await store.ReplaceScriptAsync(p2.Id, new[]
            {
                new ScriptChunk(0, "CAPTAIN", "Engage engines.", "tense", 0.6, "Firm.", "pending"),
            }, "Engage engines.");

            await store.UpsertCharacterAsync(p1.Id, "ELENA", "Bella", "", "Young mage", "Hello", @"C:\p1\elena.wav");
            await store.UpsertCharacterAsync(p2.Id, "ELENA", "Nova", "", "AI voice", "Systems online", @"C:\p2\elena.wav");

            var p1Rows = await store.GetScriptRowsAsync(p1.Id);
            var p2Rows = await store.GetScriptRowsAsync(p2.Id);
            var p1Chars = await store.GetCharactersAsync(p1.Id);
            var p2Chars = await store.GetCharactersAsync(p2.Id);

            Assert.Equal(2, p1Rows.Count);
            Assert.Single(p2Rows);
            Assert.Equal("CAPTAIN", p2Rows[0].Speaker);

            Assert.Equal(2, p1Chars.Count);
            Assert.Equal("Bella", p1Chars.First(c => c.Name == "ELENA").Voice);
            Assert.Equal(2, p2Chars.Count);
            Assert.Equal("Nova", p2Chars.First(c => c.Name == "ELENA").Voice);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task ReplaceScript_preserves_existing_character_settings_and_adds_new_speakers()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Novel", "");

            await store.UpsertCharacterAsync(project.Id, "ELENA", "Bella", "", "Warm soprano", "Hi", @"C:\elena.wav");

            await store.ReplaceScriptAsync(project.Id, new[]
            {
                new ScriptChunk(0, "ELENA", "Hello!", "happy", 0.5, "Bright.", "pending"),
                new ScriptChunk(1, "MARCUS", "Greetings.", "neutral", 0.4, "Low.", "pending"),
            });

            var chars = await store.GetCharactersAsync(project.Id);
            var elena = chars.Single(c => c.Name == "ELENA");
            var marcus = chars.Single(c => c.Name == "MARCUS");

            Assert.Equal("Bella", elena.Voice);
            Assert.Equal("Warm soprano", elena.PersonaDescription);
            Assert.Equal(@"C:\elena.wav", elena.ReferenceWavPath);
            Assert.Equal("", marcus.Voice);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task DeleteProject_removes_only_target_project_data()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var p1 = await store.CreateProjectAsync("Keep", "");
            var p2 = await store.CreateProjectAsync("DeleteMe", "");

            await store.ReplaceScriptAsync(p1.Id, new[]
            {
                new ScriptChunk(0, "NARRATOR", "Stay.", "neutral", 0.2, "Calm.", "pending"),
            });
            await store.ReplaceScriptAsync(p2.Id, new[]
            {
                new ScriptChunk(0, "GHOST", "Gone.", "neutral", 0.2, "Calm.", "pending"),
            });

            await store.DeleteProjectAsync(p2.Id);

            var summaries = await store.ListSummariesAsync();
            Assert.Single(summaries);
            Assert.Equal(p1.Id, summaries[0].Id);
            Assert.Single(await store.GetScriptRowsAsync(p1.Id));
            Assert.Empty(await store.GetScriptRowsAsync(p2.Id));
            Assert.Empty(await store.GetCharactersAsync(p2.Id));
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task EnsureSchema_upgrades_legacy_scripts_table_and_migrates_orphan_rows()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            var dbPath = Path.Combine(dir, "novel.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE "scripts" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "Speaker" TEXT NOT NULL,
                        "Text" TEXT NOT NULL,
                        "Emotion" TEXT NOT NULL,
                        "Intensity" REAL NOT NULL,
                        "Instruct" TEXT NOT NULL,
                        "Status" TEXT NOT NULL,
                        "PauseAfterMs" INTEGER NULL
                    );
                    INSERT INTO "scripts" ("Speaker", "Text", "Emotion", "Intensity", "Instruct", "Status", "PauseAfterMs")
                    VALUES ('ELENA', 'Ah!', 'fear', 0.9, 'Gasp.', 'done', NULL);
                    INSERT INTO "scripts" ("Speaker", "Text", "Emotion", "Intensity", "Instruct", "Status", "PauseAfterMs")
                    VALUES ('YOUNG ELENA', 'Wait!', 'hope', 0.5, 'Soft.', 'pending', NULL);
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            await NovelDbInitializer.EnsureSchemaAsync(
                factory,
                defaultVoice: "Aria",
                legacyAliases: new Dictionary<string, string> { ["YOUNG ELENA"] = "ELENA" },
                legacyVoiceAssignments: new Dictionary<string, string> { ["ELENA"] = @"C:\legacy\elena.wav" });

            var store = new ProjectStore(factory);
            var summaries = await store.ListSummariesAsync();
            Assert.Single(summaries);
            Assert.Equal("Default Project", summaries[0].Name);
            Assert.Equal(2, summaries[0].ScriptCount);
            Assert.Equal(1, summaries[0].RenderedCount);

            var chars = await store.GetCharactersAsync(summaries[0].Id);
            var elena = chars.Single(c => c.Name == "ELENA");
            var youngElena = chars.Single(c => c.Name == "YOUNG ELENA");
            Assert.Equal("Aria", elena.Voice);
            Assert.Equal(@"C:\legacy\elena.wav", elena.ReferenceWavPath);
            Assert.Equal("ELENA", youngElena.AliasOf);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task EnsureSchema_migrates_wal_database_to_delete_journal_mode_and_removes_sidecars()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            var dbPath = Path.Combine(dir, "novel.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA journal_mode = WAL;
                    CREATE TABLE "scripts" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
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

            await using (var checkConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Pooling = false,
            }.ToString()))
            {
                await checkConn.OpenAsync();
                await using var checkCmd = checkConn.CreateCommand();
                checkCmd.CommandText = "PRAGMA journal_mode;";
                var mode = Convert.ToString(await checkCmd.ExecuteScalarAsync());
                Assert.Equal("delete", mode, ignoreCase: true);
            }

            Assert.False(File.Exists(dbPath + "-wal"));
            Assert.False(File.Exists(dbPath + "-shm"));

            var store = new ProjectStore(factory);
            var summaries = await store.ListSummariesAsync();
            Assert.Single(summaries);
            Assert.Equal("Default Project", summaries[0].Name);
            Assert.Equal(1, summaries[0].ScriptCount);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task EnsureSchema_retries_and_succeeds_when_shm_lock_is_transient()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            var dbPath = Path.Combine(dir, "novel.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA journal_mode = WAL;
                    CREATE TABLE "scripts" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "Speaker" TEXT NOT NULL,
                        "Text" TEXT NOT NULL,
                        "Emotion" TEXT NOT NULL,
                        "Intensity" REAL NOT NULL,
                        "Instruct" TEXT NOT NULL,
                        "Status" TEXT NOT NULL,
                        "PauseAfterMs" INTEGER NULL
                    );
                    INSERT INTO "scripts" ("Speaker", "Text", "Emotion", "Intensity", "Instruct", "Status", "PauseAfterMs")
                    VALUES ('ELENA', 'Retry check', 'neutral', 0.3, 'Calm.', 'pending', NULL);
                    """;
                await cmd.ExecuteNonQueryAsync();
            }
            SqliteConnection.ClearAllPools();

            var shmLock = new FileStream(dbPath + "-shm", FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            var retrySignaled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var listener = new CallbackTraceListener(msg =>
            {
                if (msg is not null && msg.Contains("SQLite error", StringComparison.Ordinal))
                {
                    shmLock.Dispose();
                    retrySignaled.TrySetResult(true);
                }
            });
            Trace.Listeners.Add(listener);

            try
            {
                await NovelDbInitializer.EnsureSchemaAsync(factory);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                shmLock.Dispose();
            }

            Assert.True(await retrySignaled.Task);

            var store = new ProjectStore(factory);
            var summaries = await store.ListSummariesAsync();
            Assert.Single(summaries);
            Assert.Equal("Default Project", summaries[0].Name);
            Assert.Equal(1, summaries[0].ScriptCount);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task CreateProject_creates_and_updates_without_default_voice_column()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);

            var created = await store.CreateProjectAsync("Book No Default", "Initial notes");
            Assert.Equal("Book No Default", created.Name);
            Assert.Equal("Initial notes", created.Description);

            await store.UpdateProjectAsync(created.Id, "Book Renamed", "Updated notes");
            var updated = await store.GetProjectAsync(created.Id);
            Assert.NotNull(updated);
            Assert.Equal("Book Renamed", updated.Name);
            Assert.Equal("Updated notes", updated.Description);

            await store.ReplaceScriptAsync(created.Id, new[]
            {
                new ScriptChunk(0, "HERO", "Hello world.", "neutral", 0.3, "Calm.", "pending"),
            }, "Hello world.");

            var chars = await store.GetCharactersAsync(created.Id);
            var hero = Assert.Single(chars);
            Assert.Equal("HERO", hero.Name);
            Assert.Equal("", hero.Voice);

            var columns = await GetTableColumnsAsync(Path.Combine(dir, "novel.db"), "projects");
            Assert.DoesNotContain("DefaultVoice", columns, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task EnsureSchema_drops_legacy_DefaultVoice_column_from_existing_projects_table()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            var dbPath = Path.Combine(dir, "novel.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA foreign_keys = ON;
                    CREATE TABLE "projects" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "Name" TEXT NOT NULL,
                        "Description" TEXT NOT NULL,
                        "DefaultVoice" TEXT NOT NULL,
                        "SourceText" TEXT NOT NULL,
                        "CreatedAtUtc" TEXT NOT NULL,
                        "UpdatedAtUtc" TEXT NOT NULL
                    );
                    CREATE TABLE "characters" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "ProjectId" INTEGER NOT NULL,
                        "Name" TEXT NOT NULL,
                        "Voice" TEXT NOT NULL,
                        "AliasOf" TEXT NOT NULL,
                        "PersonaDescription" TEXT NOT NULL,
                        "SampleText" TEXT NOT NULL,
                        "ReferenceWavPath" TEXT NOT NULL,
                        "Notes" TEXT NOT NULL,
                        CONSTRAINT "FK_characters_projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "projects" ("Id") ON DELETE CASCADE
                    );
                    CREATE TABLE "scripts" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "ProjectId" INTEGER NULL,
                        "Speaker" TEXT NOT NULL,
                        "Text" TEXT NOT NULL,
                        "Emotion" TEXT NOT NULL,
                        "Intensity" REAL NOT NULL,
                        "Instruct" TEXT NOT NULL,
                        "Status" TEXT NOT NULL,
                        "PauseAfterMs" INTEGER NULL,
                        CONSTRAINT "FK_scripts_projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "projects" ("Id") ON DELETE CASCADE
                    );
                    INSERT INTO "projects" ("Name", "Description", "DefaultVoice", "SourceText", "CreatedAtUtc", "UpdatedAtUtc")
                    VALUES ('Legacy Book', 'Notes', 'Ryan', '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                    INSERT INTO "characters" ("ProjectId", "Name", "Voice", "AliasOf", "PersonaDescription", "SampleText", "ReferenceWavPath", "Notes")
                    VALUES (1, 'HERO', 'Bella', '', '', '', '', '');
                    INSERT INTO "scripts" ("ProjectId", "Speaker", "Text", "Emotion", "Intensity", "Instruct", "Status", "PauseAfterMs")
                    VALUES (1, 'HERO', 'Hello.', 'neutral', 0.3, 'Calm.', 'pending', NULL);
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            await NovelDbInitializer.EnsureSchemaAsync(factory);

            var columns = await GetTableColumnsAsync(dbPath, "projects");
            Assert.DoesNotContain("DefaultVoice", columns, StringComparer.OrdinalIgnoreCase);

            var store = new ProjectStore(factory);
            var summaries = await store.ListSummariesAsync();
            var legacy = Assert.Single(summaries);
            Assert.Equal("Legacy Book", legacy.Name);

            var chars = await store.GetCharactersAsync(legacy.Id);
            var hero = Assert.Single(chars);
            Assert.Equal("HERO", hero.Name);
            Assert.Equal("Bella", hero.Voice);

            var rows = await store.GetScriptRowsAsync(legacy.Id);
            var line = Assert.Single(rows);
            Assert.Equal("Hello.", line.Text);

            var added = await store.CreateProjectAsync("New Book", "After drop");
            Assert.True(added.Id > 0);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task CreateProject_clears_readonly_file_attribute_and_succeeds()
    {
        var (dir, factory) = CreateTempDbFactoryWithOptions();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var dbPath = Path.Combine(dir, "novel.db");

            File.SetAttributes(dbPath, File.GetAttributes(dbPath) | FileAttributes.ReadOnly);

            var created = await store.CreateProjectAsync("ReadOnly Cleared", "Notes");
            Assert.Equal("ReadOnly Cleared", created.Name);
            Assert.Equal((FileAttributes)0, File.GetAttributes(dbPath) & FileAttributes.ReadOnly);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task CreateProject_retries_and_succeeds_when_transient_read_lock_causes_readonly_fallback()
    {
        var (dir, factory) = CreateTempDbFactoryWithOptions();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var dbPath = Path.Combine(dir, "novel.db");

            var readLock = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var retrySignaled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var listener = new CallbackTraceListener(msg =>
            {
                if (msg is not null && msg.Contains("SQLite error 8", StringComparison.Ordinal))
                {
                    readLock.Dispose();
                    retrySignaled.TrySetResult(true);
                }
            });
            Trace.Listeners.Add(listener);

            try
            {
                var created = await store.CreateProjectAsync("Transient Lock", "");
                Assert.Equal("Transient Lock", created.Name);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                readLock.Dispose();
            }

            Assert.True(await retrySignaled.Task);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task EnsureSchema_detects_readonly_fallback_and_retries_until_writable()
    {
        var (dir, factory) = CreateTempDbFactoryWithOptions();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var dbPath = Path.Combine(dir, "novel.db");
            SqliteConnection.ClearAllPools();

            var readLock = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var retrySignaled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var listener = new CallbackTraceListener(msg =>
            {
                if (msg is not null && msg.Contains("SQLite error 8", StringComparison.Ordinal))
                {
                    readLock.Dispose();
                    retrySignaled.TrySetResult(true);
                }
            });
            Trace.Listeners.Add(listener);

            try
            {
                await NovelDbInitializer.EnsureSchemaAsync(factory);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
                readLock.Dispose();
            }

            Assert.True(await retrySignaled.Task);

            var created = await new ProjectStore(factory).CreateProjectAsync("Post Recovery", "");
            Assert.True(created.Id > 0);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task EnsureSchema_clears_readonly_attribute_on_existing_database()
    {
        var (dir, factory) = CreateTempDbFactoryWithOptions();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var dbPath = Path.Combine(dir, "novel.db");

            File.SetAttributes(dbPath, File.GetAttributes(dbPath) | FileAttributes.ReadOnly);
            await NovelDbInitializer.EnsureSchemaAsync(factory);

            Assert.Equal((FileAttributes)0, File.GetAttributes(dbPath) & FileAttributes.ReadOnly);
            var created = await new ProjectStore(factory).CreateProjectAsync("Schema Unblocked", "");
            Assert.True(created.Id > 0);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task SqliteConnectionConfigurationInterceptor_applies_busy_timeout_and_foreign_keys()
    {
        var (dir, factory) = CreateTempDbFactoryWithOptions();
        try
        {
            await using var db = factory.CreateDbContext();
            await db.Database.OpenConnectionAsync();

            var conn = db.Database.GetDbConnection();
            await using var timeoutCmd = conn.CreateCommand();
            timeoutCmd.CommandText = "PRAGMA busy_timeout;";
            var timeoutMs = Convert.ToInt64(await timeoutCmd.ExecuteScalarAsync());

            await using var fkCmd = conn.CreateCommand();
            fkCmd.CommandText = "PRAGMA foreign_keys;";
            var fkEnabled = Convert.ToInt64(await fkCmd.ExecuteScalarAsync());

            Assert.Equal(10000L, timeoutMs);
            Assert.Equal(1L, fkEnabled);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task ReplaceScript_preserves_status_and_ids_for_unchanged_rows()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Novel", "");

            var first = await store.ReplaceScriptAsync(project.Id, new[]
            {
                new ScriptChunk(0, "ELENA", "Hello!", "happy", 0.5, "Bright.", "pending"),
                new ScriptChunk(1, "MARCUS", "Greetings.", "neutral", 0.4, "Low.", "pending"),
            });
            Assert.Equal(2, first.Count);

            // Simulate rendering progress on the stored rows via a fresh context.
            var row0 = first[0];
            var row1 = first[1];
            await using (var db = factory.CreateDbContext())
            {
                var r0 = await db.ScriptRows.FirstAsync(r => r.Id == row0.Id);
                r0.Emotion = "joy";
                r0.Intensity = 0.9;
                r0.Instruct = "Radiant.";
                var r1 = await db.ScriptRows.FirstAsync(r => r.Id == row1.Id);
                r1.Status = "done";
                await db.SaveChangesAsync();
            }

            // Regenerate the SAME script text: statuses and Ids must survive.
            var second = await store.ReplaceScriptAsync(project.Id, new[]
            {
                new ScriptChunk(0, "ELENA", "Hello!", "happy", 0.5, "Bright.", "pending"),
                new ScriptChunk(1, "MARCUS", "Greetings.", "neutral", 0.4, "Low.", "pending"),
            });

            Assert.Equal(2, second.Count);
            var s0 = second.Single(r => r.Text == "Hello!");
            var s1 = second.Single(r => r.Text == "Greetings.");
            Assert.Equal(row0.Id, s0.Id);
            Assert.Equal(row1.Id, s1.Id);
            Assert.Equal("done", s1.Status);

            // ApplyReviewedScriptAsync still matches rows by Id after regeneration.
            await store.ApplyReviewedScriptAsync(project.Id, new[]
            {
                new ScriptChunk(row1.Id, "MARCUS", "Greetings.", "tense", 0.7, "Firm.", "done"),
            });
            var rows = await store.GetScriptRowsAsync(project.Id);
            var m = rows.Single(r => r.Id == row1.Id);
            Assert.Equal("tense", m.Emotion);
            Assert.Equal("done", m.Status);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task ReplaceScript_deletes_removed_rows_and_inserts_only_new()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Novel", "");

            var first = await store.ReplaceScriptAsync(project.Id, new[]
            {
                new ScriptChunk(0, "ELENA", "Keep me.", "neutral", 0.5, "Calm.", "pending"),
                new ScriptChunk(1, "MARCUS", "Drop me.", "neutral", 0.5, "Calm.", "pending"),
            });
            var keepId = first[0].Id;

            var second = await store.ReplaceScriptAsync(project.Id, new[]
            {
                new ScriptChunk(0, "ELENA", "Keep me.", "neutral", 0.5, "Calm.", "pending"),
                new ScriptChunk(1, "SOFIA", "New speaker.", "neutral", 0.5, "Calm.", "pending"),
            });

            Assert.Equal(2, second.Count);
            Assert.Contains(second, r => r.Id == keepId);
            Assert.DoesNotContain(second, r => r.Text == "Drop me.");
            Assert.Single(await store.GetCharactersAsync(project.Id), c => c.Name == "SOFIA");
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task Character_rename_updates_alias_references_to_old_name()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Novel", "");

            await store.UpsertCharacterAsync(project.Id, "ELENA", "Bella", "", "", "", "");
            await store.UpsertCharacterAsync(project.Id, "YOUNG ELENA", "Chloe", "ELENA", "", "", "");

            // SaveCharactersAsync is the edit path that carries an explicit Id: saving the
            // existing ELENA row under a new name renames it in place, and YOUNG ELENA's
            // AliasOf must follow to the new name in the same save.
            var elena = (await store.GetCharactersAsync(project.Id)).Single(c => c.Name == "ELENA");
            await store.SaveCharactersAsync(project.Id, new[]
            {
                new CharacterRow { Id = elena.Id, ProjectId = project.Id, Name = "ELENA PRIME", Voice = "Bella" },
                new CharacterRow
                {
                    ProjectId = project.Id,
                    Name = "YOUNG ELENA",
                    Voice = "Chloe",
                    AliasOf = "ELENA",
                },
            });

            var chars = await store.GetCharactersAsync(project.Id);
            var young = chars.Single(c => c.Name == "YOUNG ELENA");
            Assert.Equal("ELENA PRIME", young.AliasOf);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task SaveCharacters_rename_updates_alias_references_to_old_name()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Novel", "");

            var chars = new List<CharacterRow>
            {
                new() { ProjectId = project.Id, Name = "ELENA", Voice = "Bella" },
                new() { ProjectId = project.Id, Name = "YOUNG ELENA", Voice = "Chloe", AliasOf = "ELENA" },
            };
            await store.SaveCharactersAsync(project.Id, chars);

            var renamed = await store.GetCharactersAsync(project.Id);
            var elena = renamed.Single(c => c.Name == "ELENA");
            var young = renamed.Single(c => c.Name == "YOUNG ELENA");

            await store.SaveCharactersAsync(project.Id, new[]
            {
                new CharacterRow { Id = elena.Id, ProjectId = project.Id, Name = "ELENA PRIME", Voice = "Bella" },
                new CharacterRow { Id = young.Id, ProjectId = project.Id, Name = "YOUNG ELENA", Voice = "Chloe", AliasOf = "ELENA" },
            });

            var after = await store.GetCharactersAsync(project.Id);
            Assert.Equal("ELENA PRIME", after.Single(c => c.Name == "YOUNG ELENA").AliasOf);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task EnsureSchema_skips_orphan_migration_when_multiple_projects_exist()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var p1 = await store.CreateProjectAsync("Book One", "");
            var p2 = await store.CreateProjectAsync("Book Two", "");

            // Simulate a legacy orphan row (no project assignment).
            await using (var db = factory.CreateDbContext())
            {
                db.ScriptRows.Add(new ScriptRow { ProjectId = null, Speaker = "GHOST", Text = "orphan", Status = "pending" });
                await db.SaveChangesAsync();
            }

            await NovelDbInitializer.EnsureSchemaAsync(factory);

            var orphans = await db_CountOrphansAsync(factory);
            Assert.Equal(1, orphans);
            Assert.Empty(await store.GetScriptRowsAsync(p1.Id));
            Assert.Empty(await store.GetScriptRowsAsync(p2.Id));
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task EnsureSchema_does_not_force_delete_journal_mode_on_non_wal_databases()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            var dbPath = Path.Combine(dir, "novel.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode;";
                var before = Convert.ToString(await cmd.ExecuteScalarAsync());
                Assert.Equal("delete", before, ignoreCase: true);
            }
            SqliteConnection.ClearAllPools();

            await NovelDbInitializer.EnsureSchemaAsync(factory);
            SqliteConnection.ClearAllPools();

            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode;";
                var after = Convert.ToString(await cmd.ExecuteScalarAsync());
                Assert.Equal("delete", after, ignoreCase: true);
            }
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    private static async Task<int> db_CountOrphansAsync(SimpleDbContextFactory factory)
    {
        await using var db = factory.CreateDbContext();
        return await db.ScriptRows.CountAsync(r => r.ProjectId == null);
    }

    private static async Task<List<string>> GetTableColumnsAsync(string dbPath, string tableName)
    {
        var columns = new List<string>();
        await using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        await using var reader = await cmd.ExecuteReaderAsync();
        var nameOrdinal = reader.GetOrdinal("name");
        while (await reader.ReadAsync())
            columns.Add(reader.GetString(nameOrdinal));
        return columns;
    }

    private sealed class CallbackTraceListener(Action<string?> onMessage) : TraceListener
    {
        public override void Write(string? message) { }

        public override void WriteLine(string? message) => onMessage(message);
    }
}
