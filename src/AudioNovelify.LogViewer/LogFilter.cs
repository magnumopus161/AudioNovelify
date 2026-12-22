namespace AudioNovelify.LogViewer;

/// <summary>Filter applied when reading or querying log entries.</summary>
/// <param name="MinLevel">
/// Lowest severity to include. Info includes everything; Warn drops Info lines;
/// Error keeps only error lines. Null means no level filtering.
/// </param>
/// <param name="Contains">
/// Case-insensitive substring the message must contain. Null or empty = no text filter.
/// </param>
/// <param name="From">Inclusive lower bound on entry timestamp (lines without timestamps are excluded when set).</param>
/// <param name="To">Exclusive upper bound on entry timestamp.</param>
/// <param name="Files">
/// Restrict to these file names (e.g. "startup.log"). Null/empty = all discovered files.
/// </param>
public sealed record LogFilter(
    LogLevel? MinLevel = null,
    string? Contains = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    IReadOnlyList<string>? Files = null);

/// <summary>One page of log entries plus pagination metadata.</summary>
/// <param name="Entries">Entries on this page, newest first.</param>
/// <param name="Page">1-based page number.</param>
/// <param name="PageSize">Page size used.</param>
/// <param name="TotalMatches">Total entries matching the filter across all read files (capped files).</param>
/// <param name="HasMore">True when further pages exist.</param>
public sealed record LogPage(
    IReadOnlyList<LogEntry> Entries,
    int Page,
    int PageSize,
    int TotalMatches,
    bool HasMore);

/// <summary>Result of a tail-follow read.</summary>
/// <param name="Entries">Lines returned (up to the requested tail count), oldest first within the tail.</param>
/// <param name="File">File the tail was taken from (always the primary, newest file).</param>
/// <param name="ByteOffset">Byte position where the tail started; pass back as <c>SinceOffset</c> next time.</param>
/// <param name="FileSizeBytes">Current file size; pass back as <c>FileLength</c> next time.</param>
/// <param name="Truncated">True when rotation/truncation was detected and the tail could not be fully honored.</param>
public sealed record LogTail(
    IReadOnlyList<LogEntry> Entries,
    string File,
    long ByteOffset,
    long FileSizeBytes,
    bool Truncated);