using System.Text.RegularExpressions;

namespace AudioNovelify.LogViewer;

/// <summary>
/// Tolerant parser for AudioNovelify log lines. Handles:
///   - round-trip ("O" format) ISO timestamps: 2026-12-22T07:11:23.4567890+00:00
///   - plain ISO / space-separated timestamps: 2026-12-22T07:11:23.456 / 2026-12-22 07:11:23
///   - bracketed timestamps: [2026-12-22 07:11:23] ...
///   - level tags anywhere near the front: ERROR / ERROR: / WARN / WARNING / INFO / [ERROR]
///   - stack traces and bare messages: parsed as Info with a null timestamp.
/// Never throws on malformed input; worst case the whole line is the message.
/// </summary>
public static partial class LogLineParser
{
    // Round-trip format with 7 fractional digits + offset, e.g. 2026-12-22T07:11:23.4567890+00:00
    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:?\d{2})?)",
        RegexOptions.Compiled)]
    private static partial Regex TimestampPrefix();

    [GeneratedRegex(@"^\[(\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:?\d{2})?)\]",
        RegexOptions.Compiled)]
    private static partial Regex BracketedTimestamp();

    [GeneratedRegex(@"^\[(ERROR|WARN|WARNING|INFO|FATAL|CRITICAL|DEBUG|TRACE)\]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BracketedLevel();

    [GeneratedRegex(@"^(ERROR|WARN|WARNING|INFO|FATAL|CRITICAL|DEBUG|TRACE)\b\s*:?\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BareLevel();

    /// <summary>Parses one raw line into a <see cref="LogEntry"/>. Never throws.</summary>
    /// <param name="file">Logical file name reported with the entry.</param>
    /// <param name="offset">Byte offset of the line's first byte within the file.</param>
    /// <param name="lineNumber">1-based line number within the file.</param>
    public static LogEntry Parse(string file, long offset, long lineNumber, string raw)
    {
        var text = raw.TrimEnd('\r', '\n');
        var timestamp = default(DateTimeOffset?);
        var rest = text;

        var bracketed = BracketedTimestamp().Match(text);
        if (bracketed.Success)
        {
            timestamp = TryParseTimestamp(bracketed.Groups[1].Value);
            rest = text[bracketed.Length..];
        }
        else
        {
            var prefix = TimestampPrefix().Match(text);
            if (prefix.Success)
            {
                timestamp = TryParseTimestamp(prefix.Groups[1].Value);
                rest = text[prefix.Length..];
            }
        }

        rest = rest.TrimStart();

        var level = LogLevel.Info;
        var levelTag = "";

        var bracketLevel = BracketedLevel().Match(rest);
        if (bracketLevel.Success)
        {
            levelTag = bracketLevel.Groups[1].Value.ToUpperInvariant();
            rest = rest[bracketLevel.Length..];
        }
        else
        {
            var bareLevel = BareLevel().Match(rest);
            if (bareLevel.Success)
            {
                levelTag = bareLevel.Groups[1].Value.ToUpperInvariant();
                rest = rest[bareLevel.Length..];
            }
        }

        switch (levelTag)
        {
            case "ERROR":
            case "FATAL":
            case "CRITICAL":
                level = LogLevel.Error;
                break;
            case "WARN":
            case "WARNING":
                level = LogLevel.Warn;
                break;
            default:
                level = LogLevel.Info;
                break;
        }

        // Exception lines are informational structure, not level markers, but they
        // commonly follow a level tag; leave the message as-is for diagnostics.
        return new LogEntry(file, offset, lineNumber, timestamp, level, levelTag, rest);
    }

    private static DateTimeOffset? TryParseTimestamp(string value)
    {
        if (DateTimeOffset.TryParse(
                value,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            return parsed;
        }

        return null;
    }
}