namespace AudioNovelify.LogViewer;

/// <summary>An exception type observed in the logs with how often it appeared.</summary>
public sealed record ExceptionPattern(string ExceptionType, int Count, DateTimeOffset? FirstSeen, DateTimeOffset? LastSeen);

/// <summary>A message repeated more than the configured threshold within the window.</summary>
public sealed record RepeatedError(string NormalizedMessage, LogLevel Level, int Count, DateTimeOffset? FirstSeen, DateTimeOffset? LastSeen);

/// <summary>The last fatal-class error with its captured stack (following lines).</summary>
public sealed record FatalError(
    DateTimeOffset? Timestamp,
    string Message,
    string File,
    long LineNumber,
    IReadOnlyList<string> StackLines);

/// <summary>
/// Aggregated diagnostics over a set of parsed log entries, typically the whole
/// (capped) log directory. Produced by <see cref="LogDiagnostics.Summarize"/>.
/// </summary>
public sealed record LogSummary(
    int TotalLines,
    int ErrorCount,
    int WarnCount,
    int InfoCount,
    DateTimeOffset? FirstTimestamp,
    DateTimeOffset? LastTimestamp,
    IReadOnlyList<ExceptionPattern> Exceptions,
    IReadOnlyList<RepeatedError> RepeatedErrors,
    FatalError? LastFatal);