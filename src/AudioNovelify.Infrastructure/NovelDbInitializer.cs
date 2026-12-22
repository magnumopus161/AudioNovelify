using System.Data;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure;

public static class NovelDbInitializer
{
    private static readonly int[] RetryDelaysMs = [150, 300, 500, 800, 1200];

    public static async Task EnsureSchemaAsync(
        IDbContextFactory<NovelDbContext> factory,
        string defaultVoice = "",
        IReadOnlyDictionary<string, string>? legacyAliases = null,
        IReadOnlyDictionary<string, string>? legacyVoiceAssignments = null,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await EnsureSchemaAsync(db, defaultVoice, legacyAliases, legacyVoiceAssignments, ct);
    }

    public static async Task EnsureSchemaAsync(
        NovelDbContext db,
        string defaultVoice = "",
        IReadOnlyDictionary<string, string>? legacyAliases = null,
        IReadOnlyDictionary<string, string>? legacyVoiceAssignments = null,
        CancellationToken ct = default)
    {
        var conn = db.Database.GetDbConnection();
        var (isFileBacked, dataSource) = SqliteStorageHelper.InspectConnection(conn.ConnectionString);
        var parentDir = isFileBacked ? Path.GetDirectoryName(dataSource) : null;
        if (isFileBacked)
            SqliteStorageHelper.EnsureFileWritable(dataSource);

        for (var attempt = 0; ; attempt++)
        {
            var wasClosed = conn.State == ConnectionState.Closed;
            try
            {
                if (wasClosed)
                    await db.Database.OpenConnectionAsync(ct);

                if (isFileBacked)
                {
                    if (SqliteStorageHelper.IsConnectionReadOnly(conn))
                        throw new SqliteException($"Database '{dataSource}' was opened read-only by SQLite.", 8, 8);

                    if (!string.IsNullOrWhiteSpace(parentDir)
                        && !SqliteStorageHelper.IsDirectoryWritable(parentDir, out var dirError))
                    {
                        throw new SqliteException($"Database directory '{parentDir}' is not writable: {dirError}", 8, 1544);
                    }
                }

                await ExecuteNonQueryAsync(conn, "PRAGMA busy_timeout = 10000;", ct);
                await ExecuteNonQueryAsync(conn, "PRAGMA foreign_keys = ON;", ct);

                if (isFileBacked)
                {
                    // Only switch journal mode when the database is actually WAL, and only
                    // inside this retried loop: forcing journal_mode=DELETE on every startup
                    // took an exclusive lock and failed (or stalled) whenever another process
                    // had the file open. A non-WAL database is left untouched.
                    var currentMode = await ExecuteScalarTextAsync(conn, "PRAGMA journal_mode;", ct);
                    if (string.Equals(currentMode, "wal", StringComparison.OrdinalIgnoreCase))
                    {
                        await ExecuteNonQueryAsync(conn, "PRAGMA wal_checkpoint(TRUNCATE);", ct);
                        await ExecuteNonQueryAsync(conn, "PRAGMA journal_mode = DELETE;", ct);
                    }
                }

                await ExecuteNonQueryAsync(conn, """
                    CREATE TABLE IF NOT EXISTS "projects" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "Name" TEXT NOT NULL,
                        "Description" TEXT NOT NULL,
                        "SourceText" TEXT NOT NULL,
                        "CreatedAtUtc" TEXT NOT NULL,
                        "UpdatedAtUtc" TEXT NOT NULL
                    );
                    """, ct);

                if (await ColumnExistsAsync(conn, "projects", "DefaultVoice", ct))
                {
                    await ExecuteNonQueryAsync(conn, """
                        ALTER TABLE "projects" DROP COLUMN "DefaultVoice";
                        """, ct);
                }

                await ExecuteNonQueryAsync(conn, """
                    CREATE TABLE IF NOT EXISTS "characters" (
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
                    """, ct);

                await ExecuteNonQueryAsync(conn, """
                    CREATE UNIQUE INDEX IF NOT EXISTS "IX_characters_ProjectId_Name"
                    ON "characters" ("ProjectId", "Name");
                    """, ct);

                await ExecuteNonQueryAsync(conn, """
                    CREATE TABLE IF NOT EXISTS "scripts" (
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
                    """, ct);

                if (!await ColumnExistsAsync(conn, "scripts", "ProjectId", ct))
                {
                    await ExecuteNonQueryAsync(conn, """
                        ALTER TABLE "scripts" ADD COLUMN "ProjectId" INTEGER NULL;
                        """, ct);
                }

                await ExecuteNonQueryAsync(conn, """
                    CREATE INDEX IF NOT EXISTS "IX_scripts_ProjectId"
                    ON "scripts" ("ProjectId");
                    """, ct);

                // Claim timestamp for stuck-row recovery (JobStore). Nullable: only rows
                // actively marked "generating" carry a timestamp.
                if (!await ColumnExistsAsync(conn, "scripts", "StartedAtUtc", ct))
                {
                    await ExecuteNonQueryAsync(conn, """
                        ALTER TABLE "scripts" ADD COLUMN "StartedAtUtc" TEXT NULL;
                        """, ct);
                }

                // ---- M0 durable-backbone schema batch (additive only, idempotent) ----

                // Per-chapter annotation checkpointing: zero-based chapter position of each
                // script row. Nullable: rows without a chapter stay compatible.
                if (!await ColumnExistsAsync(conn, "scripts", "ChapterIndex", ct))
                {
                    await ExecuteNonQueryAsync(conn, """
                        ALTER TABLE "scripts" ADD COLUMN "ChapterIndex" INTEGER NULL;
                        """, ct);
                }

                // ---- M3 i18n schema batch (additive only, idempotent) ----

                // BCP-47 language tag per script row (M3 translation). Null = project default.
                if (!await ColumnExistsAsync(conn, "scripts", "Lang", ct))
                {
                    await ExecuteNonQueryAsync(conn, """
                        ALTER TABLE "scripts" ADD COLUMN "Lang" TEXT NULL;
                        """, ct);
                }

                // Source-row id each row was translated from (M3 translation). Null = original.
                if (!await ColumnExistsAsync(conn, "scripts", "TranslationOf", ct))
                {
                    await ExecuteNonQueryAsync(conn, """
                        ALTER TABLE "scripts" ADD COLUMN "TranslationOf" INTEGER NULL;
                        """, ct);
                }

                await ExecuteNonQueryAsync(conn, """
                    CREATE INDEX IF NOT EXISTS "IX_scripts_TranslationOf"
                    ON "scripts" ("TranslationOf");
                    """, ct);

                // Nullable series membership on projects (M3 series tables).
                if (!await ColumnExistsAsync(conn, "projects", "SeriesId", ct))
                {
                    await ExecuteNonQueryAsync(conn, """
                        ALTER TABLE "projects" ADD COLUMN "SeriesId" INTEGER NULL;
                        """, ct);
                }

                await ExecuteNonQueryAsync(conn, """
                    CREATE INDEX IF NOT EXISTS "IX_projects_SeriesId"
                    ON "projects" ("SeriesId");
                    """, ct);

                // Content-hash keyed takes: reuse of unchanged content instead of paying TTS.
                await ExecuteNonQueryAsync(conn, """
                    CREATE TABLE IF NOT EXISTS "takes" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "ChunkHash" TEXT NOT NULL,
                        "VoiceParamsHash" TEXT NOT NULL,
                        "WavPath" TEXT NOT NULL,
                        "CreatedAtUtc" TEXT NOT NULL,
                        "IsActive" INTEGER NOT NULL
                    );
                    """, ct);

                await ExecuteNonQueryAsync(conn, """
                    CREATE INDEX IF NOT EXISTS "IX_takes_ChunkHash_VoiceParamsHash"
                    ON "takes" ("ChunkHash", "VoiceParamsHash");
                    """, ct);

                // Annotation undo journal (snapshot/restore entries).
                await ExecuteNonQueryAsync(conn, """
                    CREATE TABLE IF NOT EXISTS "undo_journal" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "ProjectId" INTEGER NULL,
                        "OpKind" TEXT NOT NULL,
                        "PayloadJson" TEXT NOT NULL,
                        "CreatedAtUtc" TEXT NOT NULL,
                        "IsRestored" INTEGER NOT NULL
                    );
                    """, ct);

                // Pipeline run + per-stage persistence (resume support).
                await ExecuteNonQueryAsync(conn, """
                    CREATE TABLE IF NOT EXISTS "pipeline_runs" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "ProjectId" INTEGER NOT NULL,
                        "Status" TEXT NOT NULL,
                        "CurrentStage" TEXT NOT NULL,
                        "CostSpent" REAL NOT NULL,
                        "CreatedAtUtc" TEXT NOT NULL
                    );
                    """, ct);

                await ExecuteNonQueryAsync(conn, """
                    CREATE INDEX IF NOT EXISTS "IX_pipeline_runs_ProjectId"
                    ON "pipeline_runs" ("ProjectId");
                    """, ct);

                await ExecuteNonQueryAsync(conn, """
                    CREATE TABLE IF NOT EXISTS "pipeline_stages" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "RunId" INTEGER NOT NULL,
                        "Stage" TEXT NOT NULL,
                        "Status" TEXT NOT NULL,
                        "StartedAtUtc" TEXT NULL,
                        "FinishedAtUtc" TEXT NULL,
                        "Error" TEXT NULL,
                        CONSTRAINT "FK_pipeline_stages_pipeline_runs_RunId" FOREIGN KEY ("RunId") REFERENCES "pipeline_runs" ("Id") ON DELETE CASCADE
                    );
                    """, ct);

                await ExecuteNonQueryAsync(conn, """
                    CREATE INDEX IF NOT EXISTS "IX_pipeline_stages_RunId"
                    ON "pipeline_stages" ("RunId");
                    """, ct);

                // Minimal series tables (M3 backbone).
                await ExecuteNonQueryAsync(conn, """
                    CREATE TABLE IF NOT EXISTS "series" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "Name" TEXT NOT NULL
                    );
                    """, ct);

                await ExecuteNonQueryAsync(conn, """
                    CREATE TABLE IF NOT EXISTS "series_characters" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "SeriesId" INTEGER NOT NULL,
                        "Name" TEXT NOT NULL,
                        "VisualDescription" TEXT NOT NULL,
                        "VoiceJson" TEXT NOT NULL,
                        CONSTRAINT "FK_series_characters_series_SeriesId" FOREIGN KEY ("SeriesId") REFERENCES "series" ("Id") ON DELETE CASCADE
                    );
                    """, ct);

                await ExecuteNonQueryAsync(conn, """
                    CREATE UNIQUE INDEX IF NOT EXISTS "IX_series_characters_SeriesId_Name"
                    ON "series_characters" ("SeriesId", "Name");
                    """, ct);

                break;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 14 or 5 or 8)
            {
                if (attempt >= RetryDelaysMs.Length)
                {
                    throw new InvalidOperationException(
                        $"Unable to initialize SQLite database at '{dataSource}' (SQLite error {ex.SqliteErrorCode}/{ex.SqliteExtendedErrorCode}): {ex.Message}",
                        ex);
                }

                Trace.TraceWarning(
                    $"SQLite error {ex.SqliteErrorCode}/{ex.SqliteExtendedErrorCode} opening '{dataSource}' (attempt {attempt + 1}/{RetryDelaysMs.Length + 1}): {ex.Message}");

                if (wasClosed && conn.State != ConnectionState.Closed)
                    await db.Database.CloseConnectionAsync();

                if (isFileBacked)
                {
                    SqliteStorageHelper.EnsureFileWritable(dataSource);
                    SqliteConnection.ClearAllPools();
                }

                await Task.Delay(RetryDelaysMs[attempt], ct);
            }
            finally
            {
                if (wasClosed && conn.State != ConnectionState.Closed)
                    await db.Database.CloseConnectionAsync();
            }
        }

        // Legacy orphan migration runs INSIDE the retry loop (transient lock/readonly errors
        // are retried) and only when the target is unambiguous, so orphans are never dumped
        // into an arbitrary lowest-Id project while several real projects exist.
        for (var attempt = 0; ; attempt++)
        {
            var wasClosed = conn.State == ConnectionState.Closed;
            try
            {
                if (wasClosed)
                    await db.Database.OpenConnectionAsync(ct);

                if (isFileBacked)
                {
                    if (SqliteStorageHelper.IsConnectionReadOnly(conn))
                        throw new SqliteException($"Database '{dataSource}' was opened read-only by SQLite.", 8, 8);

                    await ExecuteNonQueryAsync(conn, "PRAGMA busy_timeout = 10000;", ct);
                    await ExecuteNonQueryAsync(conn, "PRAGMA foreign_keys = ON;", ct);
                }

                await MigrateLegacyOrphansAsync(db, defaultVoice, legacyAliases, legacyVoiceAssignments, ct);
                break;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 14 or 5 or 8)
            {
                if (attempt >= RetryDelaysMs.Length)
                {
                    throw new InvalidOperationException(
                        $"Unable to migrate legacy orphan rows in SQLite database at '{dataSource}' (SQLite error {ex.SqliteErrorCode}/{ex.SqliteExtendedErrorCode}): {ex.Message}",
                        ex);
                }

                Trace.TraceWarning(
                    $"SQLite error {ex.SqliteErrorCode}/{ex.SqliteExtendedErrorCode} migrating orphans in '{dataSource}' (attempt {attempt + 1}/{RetryDelaysMs.Length + 1}): {ex.Message}");

                if (wasClosed && conn.State != ConnectionState.Closed)
                    await db.Database.CloseConnectionAsync();

                if (isFileBacked)
                {
                    SqliteStorageHelper.EnsureFileWritable(dataSource);
                    SqliteConnection.ClearAllPools();
                }

                await Task.Delay(RetryDelaysMs[attempt], ct);
            }
            finally
            {
                if (wasClosed && conn.State != ConnectionState.Closed)
                    await db.Database.CloseConnectionAsync();
            }
        }
    }

    private static async Task MigrateLegacyOrphansAsync(
        NovelDbContext db,
        string defaultVoice,
        IReadOnlyDictionary<string, string>? legacyAliases,
        IReadOnlyDictionary<string, string>? legacyVoiceAssignments,
        CancellationToken ct)
    {
        var orphans = await db.ScriptRows.Where(r => r.ProjectId == null).ToListAsync(ct);
        if (orphans.Count == 0)
            return;

        // Only migrate when the target is unambiguous: exactly one project exists (the orphans
        // belong there) or no projects exist at all (a fresh legacy database). With multiple
        // projects there is no safe target; leave the orphans alone rather than dumping every
        // row into an arbitrary lowest-Id project.
        var projectCount = await db.Projects.CountAsync(ct);
        if (projectCount > 1)
        {
            Trace.TraceWarning(
                $"Skipping legacy orphan migration: {orphans.Count} unassigned script row(s) found but {projectCount} projects exist; resolve project assignment manually.");
            return;
        }

        var effectiveDefaultVoice = (defaultVoice ?? "").Trim();
        var project = await db.Projects.OrderBy(p => p.Id).FirstOrDefaultAsync(ct);
        if (project is null)
        {
            var now = DateTime.UtcNow;
            project = new ProjectRow
            {
                Name = "Default Project",
                Description = "Migrated from existing script workspace",
                SourceText = "",
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };
            db.Projects.Add(project);
            await db.SaveChangesAsync(ct);
        }

        foreach (var row in orphans)
            row.ProjectId = project.Id;

        var aliasLookup = ToCaseInsensitiveLookup(legacyAliases);
        var refLookup = ToCaseInsensitiveLookup(legacyVoiceAssignments);

        var speakers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in orphans)
        {
            var sp = row.Speaker.Trim();
            if (sp.Length > 0)
                speakers.Add(sp);
        }
        foreach (var k in aliasLookup.Keys)
        {
            if (k.Length > 0)
                speakers.Add(k);
        }
        foreach (var k in refLookup.Keys)
        {
            if (k.Length > 0)
                speakers.Add(k);
        }

        var existingChars = await db.Characters
            .Where(c => c.ProjectId == project.Id)
            .Select(c => c.Name)
            .ToListAsync(ct);
        var existingSet = new HashSet<string>(existingChars, StringComparer.OrdinalIgnoreCase);

        foreach (var speaker in speakers)
        {
            if (!existingSet.Add(speaker))
                continue;

            aliasLookup.TryGetValue(speaker, out var aliasOf);
            refLookup.TryGetValue(speaker, out var refWav);
            db.Characters.Add(new CharacterRow
            {
                ProjectId = project.Id,
                Name = speaker,
                Voice = effectiveDefaultVoice,
                AliasOf = aliasOf ?? "",
                ReferenceWavPath = refWav ?? "",
            });
        }

        await db.SaveChangesAsync(ct);
    }

    private static Dictionary<string, string> ToCaseInsensitiveLookup(IReadOnlyDictionary<string, string>? source)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (source is null)
            return dict;
        foreach (var (k, v) in source)
        {
            var key = k?.Trim() ?? "";
            if (key.Length > 0)
                dict[key] = v?.Trim() ?? "";
        }
        return dict;
    }

    private static async Task<string?> ExecuteScalarTextAsync(System.Data.Common.DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : Convert.ToString(result);
    }

    private static async Task ExecuteNonQueryAsync(System.Data.Common.DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> ColumnExistsAsync(
        System.Data.Common.DbConnection conn,
        string tableName,
        string columnName,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var nameOrdinal = reader.GetOrdinal("name");
        while (await reader.ReadAsync(ct))
        {
            var existing = reader.GetString(nameOrdinal);
            if (string.Equals(existing, columnName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
