using AudioNovelify.LogViewer;

namespace AudioNovelify.Uno.Services;

/// <summary>
/// Facade over <see cref="LogReader"/> for the Uno app: points at the same data
/// directory the app writes startup.log and error.log to (StoragePaths pattern:
/// files live directly under LocalApplicationData\AudioNovelify), exposes
/// filtered/paged queries and tail-follow for a Logs view, and produces
/// aggregated diagnostics via <see cref="SummarizeAsync"/>.
///
/// Pure facade: all parsing, rotation handling, caps and paging live in the
/// standalone AudioNovelify.LogViewer project, so wiring this in only needs a
/// ProjectReference from AudioNovelify.Uno to AudioNovelify.LogViewer.
/// Wiring steps: src/AudioNovelify.LogViewer/integration-notes.md.
/// </summary>
public sealed class LogViewerService
{
    /// <summary>Default data dir, mirroring StoragePaths.DefaultDataDir("AudioNovelify").</summary>
    public static string DefaultLogDir =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioNovelify");

    private readonly LogReader _reader;

    public LogViewerService(string? logDir = null, long maxBytes = LogReader.DefaultMaxBytes)
    {
        _reader = new LogReader(logDir ?? DefaultLogDir, maxBytes);
    }

    /// <summary>Log files present in the log dir, newest first (includes .1/.bak rotations).</summary>
    public IReadOnlyList<RotatedLogFile> DiscoverFiles() => _reader.DiscoverFiles();

    /// <summary>
    /// One page of matching entries, newest first (page size 200 by default).
    /// Filters by minimum level, case-insensitive text, and timestamp range.
    /// </summary>
    public Task<LogPage> QueryAsync(
        LogLevel? minLevel = null,
        string? contains = null,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        IReadOnlyList<string>? files = null,
        int page = 1,
        int pageSize = LogReader.DefaultPageSize,
        CancellationToken ct = default)
    {
        var filter = new LogFilter(minLevel, contains, from, to, files);
        return _reader.QueryPageAsync(filter, page, pageSize, ct);
    }

    /// <summary>
    /// Tail-follow: last <paramref name="lines"/> lines (or new lines since the
    /// previous call's offset/length) for live-follow UIs.
    /// </summary>
    public Task<LogTail> TailAsync(
        string? fileName = null,
        int lines = LogReader.DefaultPageSize,
        long sinceOffset = 0,
        long? fileLength = null,
        CancellationToken ct = default) =>
        _reader.TailAsync(fileName, lines, sinceOffset, fileLength, ct);

    /// <summary>
    /// Aggregated diagnostics: exception types + counts, repeated errors
    /// (same normalized message more than <paramref name="repeatThreshold"/>
    /// times), and the last fatal error with its stack.
    /// </summary>
    public async Task<LogSummary> SummarizeAsync(
        int repeatThreshold = LogDiagnostics.DefaultRepeatThreshold,
        DateTimeOffset? windowFrom = null,
        CancellationToken ct = default)
    {
        // Read every page within the byte cap, then summarize.
        var all = new List<LogEntry>();
        var page = 1;
        while (true)
        {
            var result = await _reader.QueryPageAsync(null, page, LogReader.DefaultPageSize, ct);
            all.AddRange(result.Entries);
            if (!result.HasMore)
                break;
            page++;
        }

        return LogDiagnostics.Summarize(all, repeatThreshold, windowFrom);
    }
}