using System.Text.RegularExpressions;

namespace AudioNovelify.LogViewer;

/// <summary>
/// Extracts common failure patterns from parsed log entries: exception types
/// with counts, repeated errors (same normalized message above a threshold
/// within the analyzed window), and the last fatal-class error with its
/// captured stack (following indented/continuation lines).
/// </summary>
public static partial class LogDiagnostics
{
    /// <summary>A message repeated more often than this within the window is a RepeatedError.</summary>
    public const int DefaultRepeatThreshold = 5;

    /// <summary>Maximum distinct exception patterns reported (by count, descending).</summary>
    public const int MaxExceptionPatterns = 25;

    /// <summary>Maximum repeated-error groups reported (by count, descending).</summary>
    public const int MaxRepeatedErrors = 25;

    // "System.IO.FileNotFoundException: message" / at-most namespace-qualified types.
    [GeneratedRegex(@"\b[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)*\.[A-Z][A-Za-z0-9_]*(?:Exception|Error)\b(?=[\s:,(]|$)",
        RegexOptions.Compiled)]
    private static partial Regex ExceptionPattern();

    // Stack/continuation lines: leading whitespace or "at ..." frames.
    private static bool IsStackLine(string message) =>
        message.StartsWith("at ", StringComparison.Ordinal) ||
        message.StartsWith("   ", StringComparison.Ordinal) ||
        message.StartsWith('\t') ||
        message.StartsWith("--- End of stack trace", StringComparison.Ordinal);

    /// <summary>
    /// Builds a <see cref="LogSummary"/> over the given entries. Entries should
    /// already be the reader's output (file-capped). Ordering of entries does
    /// not matter except for <see cref="LastFatal"/>, which uses the entry with
    /// the latest timestamp (falling back to file/offset order when untimed).
    /// </summary>
    public static LogSummary Summarize(
        IReadOnlyList<LogEntry> entries,
        int repeatThreshold = DefaultRepeatThreshold,
        DateTimeOffset? windowFrom = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (repeatThreshold < 2)
            throw new ArgumentOutOfRangeException(nameof(repeatThreshold), "Threshold must be at least 2.");

        var errorCount = 0;
        var warnCount = 0;
        var infoCount = 0;
        DateTimeOffset? first = null;
        DateTimeOffset? last = null;

        var exceptions = new Dictionary<string, ExceptionAcc>(StringComparer.Ordinal);
        var repeated = new Dictionary<string, RepeatAcc>(StringComparer.Ordinal);
        LogEntry? lastFatal = null;
        var lastFatalRank = (long)0;

        foreach (var entry in entries)
        {
            switch (entry.Level)
            {
                case LogLevel.Error: errorCount++; break;
                case LogLevel.Warn: warnCount++; break;
                default: infoCount++; break;
            }

            if (entry.Timestamp is { } ts)
            {
                if (windowFrom is { } from && ts < from)
                    continue; // outside the diagnostics window

                if (first is null || ts < first.Value) first = ts;
                if (last is null || ts > last.Value) last = ts;
            }

            // Exception patterns.
            foreach (Match match in ExceptionPattern().Matches(entry.Message))
            {
                var type = match.Value;
                if (!exceptions.TryGetValue(type, out var acc))
                {
                    acc = new ExceptionAcc(type);
                    exceptions[type] = acc;
                }

                acc.Count++;
                if (entry.Timestamp is { } excTs)
                {
                    if (acc.FirstSeen is null || excTs < acc.FirstSeen) acc.FirstSeen = excTs;
                    if (acc.LastSeen is null || excTs > acc.LastSeen) acc.LastSeen = excTs;
                }
            }

            // Repeated messages: normalize digits and GUIDs so the same error
            // with varying ids collapses into one group.
            var key = Normalize(entry.Message);
            if (key.Length > 0)
            {
                if (!repeated.TryGetValue(key, out var acc))
                {
                    acc = new RepeatAcc(key, entry.Level);
                    repeated[key] = acc;
                }

                acc.Count++;
                if (entry.Timestamp is { } repTs)
                {
                    if (acc.FirstSeen is null || repTs < acc.FirstSeen) acc.FirstSeen = repTs;
                    if (acc.LastSeen is null || repTs > acc.LastSeen) acc.LastSeen = repTs;
                }
            }

            // Last fatal: error-level entries win by timestamp; among untimed,
            // file/offset order. Only ERROR level counts (warn repeats don't).
            if (entry.Level == LogLevel.Error)
            {
                var rank = ComputeRank(entry);
                if (lastFatal is null || rank > lastFatalRank)
                {
                    lastFatal = entry;
                    lastFatalRank = rank;
                }
            }
        }

        var exceptionList = exceptions.Values
            .OrderByDescending(e => e.Count)
            .ThenBy(e => e.ExceptionType, StringComparer.Ordinal)
            .Take(MaxExceptionPatterns)
            .Select(e => new ExceptionPattern(e.ExceptionType, e.Count, e.FirstSeen, e.LastSeen))
            .ToList();

        var repeatedList = repeated.Values
            .Where(r => r.Count > repeatThreshold)
            .OrderByDescending(r => r.Count)
            .ThenBy(r => r.NormalizedMessage, StringComparer.Ordinal)
            .Take(MaxRepeatedErrors)
            .Select(r => new RepeatedError(r.NormalizedMessage, r.Level, r.Count, r.FirstSeen, r.LastSeen))
            .ToList();

        FatalError? fatal = null;
        if (lastFatal is not null)
        {
            var stack = new List<string>();
            foreach (var candidate in entries)
            {
                if (candidate.LineNumber == lastFatal.LineNumber &&
                    string.Equals(candidate.File, lastFatal.File, StringComparison.Ordinal))
                {
                    // The fatal line itself: skip (its message is captured above).
                    continue;
                }

                if (IsStackLine(candidate.Message))
                    stack.Add(candidate.Message.Trim());
            }

            fatal = new FatalError(lastFatal.Timestamp, lastFatal.Message, lastFatal.File, lastFatal.LineNumber, stack);
        }

        return new LogSummary(
            entries.Count,
            errorCount,
            warnCount,
            infoCount,
            first,
            last,
            exceptionList,
            repeatedList,
            fatal);
    }

    /// <summary>
    /// Ranking used to find the "last" error: timestamp when present (as ticks),
    /// otherwise a position-based fallback so file order still decides.
    /// </summary>
    private static long ComputeRank(LogEntry entry) =>
        entry.Timestamp.HasValue
            ? entry.Timestamp.Value.UtcTicks
            : long.MaxValue - (entry.Offset + 1); // untimed entries rank newest (trailing stack blocks follow the last timed line)

    /// <summary>Collapses varying ids (digits, GUIDs, hex) so repeated errors group.</summary>
    internal static string Normalize(string message)
    {
        var text = GuidPattern().Replace(message, "<id>");
        text = HexPattern().Replace(text, "<h>");
        text = NumberPattern().Replace(text, "<n>");
        return text.Trim();
    }

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled)]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"\b\d+\b", RegexOptions.Compiled)]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"\b0x[0-9a-fA-F]+\b", RegexOptions.Compiled)]
    private static partial Regex HexPattern();

    private sealed class ExceptionAcc(string exceptionType)
    {
        public string ExceptionType { get; } = exceptionType;
        public int Count { get; set; }
        public DateTimeOffset? FirstSeen { get; set; }
        public DateTimeOffset? LastSeen { get; set; }
    }

    private sealed class RepeatAcc(string normalizedMessage, LogLevel level)
    {
        public string NormalizedMessage { get; } = normalizedMessage;
        public LogLevel Level { get; } = level;
        public int Count { get; set; }
        public DateTimeOffset? FirstSeen { get; set; }
        public DateTimeOffset? LastSeen { get; set; }
    }
}