using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SQLitePCL;

namespace AudioNovelify.Infrastructure;

/// <summary>
/// Helpers for configuring SQLite connections, verifying filesystem writability, and retrying transient lock or read-only fallbacks.
/// </summary>
public static class SqliteStorageHelper
{
    private static readonly int[] WriteRetryDelaysMs = [100, 250, 500, 1000];

    /// <summary>
    /// Inspects a SQLite connection string and returns whether it targets a file-backed database along with its data source path.
    /// </summary>
    public static (bool IsFileBacked, string DataSource) InspectConnection(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            return (false, string.Empty);

        var builder = new SqliteConnectionStringBuilder(connectionString);
        var dataSource = builder.DataSource ?? string.Empty;
        if (string.IsNullOrWhiteSpace(dataSource)
            || string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
            || dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return (false, dataSource);
        }

        return (true, dataSource);
    }

    /// <summary>
    /// Builds <see cref="DbContextOptions{NovelDbContext}"/> configured for read-write SQLite access with per-connection pragmas.
    /// </summary>
    public static DbContextOptions<NovelDbContext> CreateDbOptions(string dbPath, bool pooling = false)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 15,
            Pooling = pooling,
        }.ToString();

        return new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite(connectionString)
            .AddInterceptors(new SqliteConnectionConfigurationInterceptor())
            .Options;
    }

    /// <summary>
    /// Ensures the database parent directory exists and clears any stray <see cref="FileAttributes.ReadOnly"/> flag on the database and sidecar files.
    /// </summary>
    public static void EnsureFileWritable(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            return;

        var parentDir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            try
            {
                Directory.CreateDirectory(parentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceWarning($"Unable to create SQLite directory '{parentDir}': {ex.Message}");
            }
        }

        ClearReadOnlyAttribute(dbPath);
        ClearReadOnlyAttribute(dbPath + "-journal");
        ClearReadOnlyAttribute(dbPath + "-wal");
        ClearReadOnlyAttribute(dbPath + "-shm");
    }

    /// <summary>
    /// Verifies that files can be created and written inside <paramref name="directoryPath"/>.
    /// </summary>
    public static bool IsDirectoryWritable(string directoryPath, out string? error)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            var probePath = Path.Combine(directoryPath, $".write-probe-{Guid.NewGuid():N}.tmp");
            using (new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if SQLite opened the main database in read-only mode (including silent Windows fallback).
    /// </summary>
    public static bool IsConnectionReadOnly(DbConnection conn) =>
        conn.State == ConnectionState.Open
        && conn is SqliteConnection { Handle: not null } sqliteConn
        && raw.sqlite3_db_readonly(sqliteConn.Handle, "main") == 1;

    /// <summary>
    /// Searches an exception and its inner chain for a transient SQLite error (5 = busy, 8 = readonly, 14 = cantopen).
    /// </summary>
    public static bool TryGetTransientSqliteError(Exception ex, out SqliteException sqliteException)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqliteEx && sqliteEx.SqliteErrorCode is 5 or 8 or 14)
            {
                sqliteException = sqliteEx;
                return true;
            }
        }

        sqliteException = null!;
        return false;
    }

    /// <summary>
    /// Executes a database write operation against a fresh <see cref="NovelDbContext"/> with retries on transient SQLite lock or read-only errors.
    /// </summary>
    /// <remarks>
    /// Retries re-run the entire <paramref name="operation"/> lambda, so the lambda must be
    /// idempotent (or safe to re-run): build and mutate entities inside the lambda and let
    /// <c>SaveChangesAsync</c> define the commit point. Any work that must run exactly once
    /// (external calls, non-idempotent side effects) belongs AFTER this call returns, outside
    /// the retried lambda. Connection pools are cleared only on retry backoff, before the next
    /// attempt; the success path leaves pools alone.
    /// </remarks>
    public static async Task<T> ExecuteWriteAsync<T>(
        IDbContextFactory<NovelDbContext> dbFactory,
        Func<NovelDbContext, Task<T>> operation,
        CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var isFileBacked = false;
            var dataSource = string.Empty;

            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                (isFileBacked, dataSource) = InspectConnection(db.Database.GetDbConnection().ConnectionString);
                if (isFileBacked)
                    EnsureFileWritable(dataSource);

                // The operation lambda IS retried on transient SQLite errors; keep it
                // idempotent and commit-scoped (see remarks above).
                var result = await operation(db);
                return result;
            }
            catch (Exception ex) when (TryGetTransientSqliteError(ex, out var sqliteEx))
            {
                if (attempt >= WriteRetryDelaysMs.Length)
                {
                    var (dirWritable, attrs) = DescribeWriteDiagnostics(isFileBacked, dataSource);
                    throw new InvalidOperationException(
                        $"Database write failed at '{dataSource}' (SQLite error {sqliteEx.SqliteErrorCode}/{sqliteEx.SqliteExtendedErrorCode}, dirWritable={dirWritable}, attrs={attrs}): {sqliteEx.Message}",
                        ex);
                }

                Trace.TraceWarning(
                    $"SQLite error {sqliteEx.SqliteErrorCode}/{sqliteEx.SqliteExtendedErrorCode} writing '{dataSource}' (attempt {attempt + 1}/{WriteRetryDelaysMs.Length + 1}): {sqliteEx.Message}");

                if (isFileBacked)
                {
                    EnsureFileWritable(dataSource);
                    SqliteConnection.ClearAllPools();
                }

                await Task.Delay(WriteRetryDelaysMs[attempt], ct);
            }
        }
    }

    /// <summary>
    /// Executes a void database write operation against a fresh <see cref="NovelDbContext"/> with retries on transient SQLite lock or read-only errors.
    /// </summary>
    public static Task ExecuteWriteAsync(
        IDbContextFactory<NovelDbContext> dbFactory,
        Func<NovelDbContext, Task> operation,
        CancellationToken ct = default) =>
        ExecuteWriteAsync(dbFactory, async db =>
        {
            await operation(db);
            return true;
        }, ct);

    private static void ClearReadOnlyAttribute(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceWarning($"Unable to clear ReadOnly attribute on '{path}': {ex.Message}");
        }
    }

    private static (bool DirWritable, string Attrs) DescribeWriteDiagnostics(bool isFileBacked, string dataSource)
    {
        if (!isFileBacked)
            return (true, "in-memory");

        var parentDir = Path.GetDirectoryName(dataSource);
        var dirWritable = string.IsNullOrWhiteSpace(parentDir) || IsDirectoryWritable(parentDir, out _);
        string attrs;
        try
        {
            attrs = File.Exists(dataSource) ? File.GetAttributes(dataSource).ToString() : "missing";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            attrs = $"error:{ex.Message}";
        }

        return (dirWritable, attrs);
    }
}

/// <summary>
/// Clears stray read-only attributes before opening file-backed SQLite connections and applies per-connection pragmas once opened.
/// </summary>
public sealed class SqliteConnectionConfigurationInterceptor : DbConnectionInterceptor
{
    /// <inheritdoc />
    public override InterceptionResult ConnectionOpening(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result)
    {
        PrepareConnection(connection);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        PrepareConnection(connection);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        ApplyPragmas(connection);
        base.ConnectionOpened(connection, eventData);
    }

    /// <inheritdoc />
    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await ApplyPragmasAsync(connection, cancellationToken);
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
    }

    private static void PrepareConnection(DbConnection connection)
    {
        if (connection is not SqliteConnection)
            return;

        var (isFileBacked, dataSource) = SqliteStorageHelper.InspectConnection(connection.ConnectionString);
        if (isFileBacked)
            SqliteStorageHelper.EnsureFileWritable(dataSource);
    }

    private static void ApplyPragmas(DbConnection connection)
    {
        if (connection is not SqliteConnection)
            return;

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout = 10000;\nPRAGMA foreign_keys = ON;";
        cmd.ExecuteNonQuery();
    }

    private static async Task ApplyPragmasAsync(DbConnection connection, CancellationToken ct)
    {
        if (connection is not SqliteConnection)
            return;

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout = 10000;\nPRAGMA foreign_keys = ON;";
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
