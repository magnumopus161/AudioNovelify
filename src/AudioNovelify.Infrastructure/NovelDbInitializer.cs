using System.Data;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure;

public static class NovelDbInitializer
{
    public static async Task EnsureSchemaAsync(
        IDbContextFactory<NovelDbContext> factory,
        string defaultVoice = "Ryan",
        IReadOnlyDictionary<string, string>? legacyAliases = null,
        IReadOnlyDictionary<string, string>? legacyVoiceAssignments = null,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await EnsureSchemaAsync(db, defaultVoice, legacyAliases, legacyVoiceAssignments, ct);
    }

    public static async Task EnsureSchemaAsync(
        NovelDbContext db,
        string defaultVoice = "Ryan",
        IReadOnlyDictionary<string, string>? legacyAliases = null,
        IReadOnlyDictionary<string, string>? legacyVoiceAssignments = null,
        CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);

        var conn = db.Database.GetDbConnection();
        var wasClosed = conn.State == ConnectionState.Closed;
        if (wasClosed)
            await db.Database.OpenConnectionAsync(ct);

        try
        {
            await ExecuteNonQueryAsync(conn, """
                CREATE TABLE IF NOT EXISTS "projects" (
                    "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    "Name" TEXT NOT NULL,
                    "Description" TEXT NOT NULL,
                    "DefaultVoice" TEXT NOT NULL,
                    "SourceText" TEXT NOT NULL,
                    "CreatedAtUtc" TEXT NOT NULL,
                    "UpdatedAtUtc" TEXT NOT NULL
                );
                """, ct);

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
        }
        finally
        {
            if (wasClosed && conn.State != ConnectionState.Closed)
                await db.Database.CloseConnectionAsync();
        }

        await MigrateLegacyOrphansAsync(db, defaultVoice, legacyAliases, legacyVoiceAssignments, ct);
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

        var effectiveDefaultVoice = string.IsNullOrWhiteSpace(defaultVoice) ? "Ryan" : defaultVoice.Trim();
        var project = await db.Projects.OrderBy(p => p.Id).FirstOrDefaultAsync(ct);
        if (project is null)
        {
            var now = DateTime.UtcNow;
            project = new ProjectRow
            {
                Name = "Default Project",
                Description = "Migrated from existing script workspace",
                DefaultVoice = effectiveDefaultVoice,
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
