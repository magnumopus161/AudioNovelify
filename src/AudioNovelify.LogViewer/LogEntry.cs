namespace AudioNovelify.LogViewer;

/// <summary>Parsed severity of a single log line. Ordered ascending by severity.</summary>
public enum LogLevel
{
    /// <summary>Line carried an explicit INFO marker, or was an unclassified message line.</summary>
    Info = 0,

    /// <summary>Line carried an explicit WARN/WARNING marker.</summary>
    Warn = 1,

    /// <summary>Line carried an explicit ERROR/FATAL/CRITICAL marker.</summary>
    Error = 2,
}

/// <summary>
/// One parsed log line. <see cref="Timestamp"/> is null when the line had no
/// leading timestamp (continuation/stack lines, bare messages); such lines keep
/// the timestamp of the previous parsed line via <see cref="SourceTimestamp"/>
/// only when the reader supplies one (see <see cref="LogReader.ReadEntriesAsync"/>).
/// </summary>
public sealed record LogEntry(
    string File,
    long Offset,
    long LineNumber,
    DateTimeOffset? Timestamp,
    LogLevel Level,
    string LevelTag,
    string Message);