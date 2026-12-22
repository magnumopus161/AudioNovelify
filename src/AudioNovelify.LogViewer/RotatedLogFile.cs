namespace AudioNovelify.LogViewer;

/// <summary>One rotated-log file discovered in the log directory.</summary>
/// <param name="FileName">File name relative to the log directory (e.g. "startup.log.1").</param>
/// <param name="BaseName">Logical log name shared with rotation siblings (e.g. "startup").</param>
/// <param name="IsRotated">True when the file is a rotated sibling (.1, .bak, ...).</param>
/// <param name="RotationIndex">
/// Numeric rotation index when the suffix is numeric ("startup.log.1" -> 1, .2 -> 2;
/// higher = older). Null for non-numeric suffixes such as ".bak".
/// </param>
/// <param name="LastWriteUtc">File's last-write timestamp, used to order files newest first.</param>
public sealed record RotatedLogFile(
    string FileName,
    string BaseName,
    bool IsRotated,
    int? RotationIndex,
    DateTimeOffset LastWriteUtc);

/// <summary>
/// Discovers and orders the log files in a directory following the app's
/// StoragePaths convention (log files live directly under the data dir:
/// startup.log, error.log), including rotation siblings written as
/// "&lt;name&gt;.log.1" .. "&lt;name&gt;.log.N" and "&lt;name&gt;.log.bak".
/// Files that do not match the known patterns are ignored so unrelated
/// files in the directory never break the viewer.
/// </summary>
public static class LogFileDiscovery
{
    private static readonly string[] KnownLogNames = ["startup.log", "error.log"];

    // <base>.log / <base>.log.<digits> / <base>.log.bak
    private static readonly System.Text.RegularExpressions.Regex RotationPattern = new(
        @"^(?<base>.+)\.log(?:\.(?<index>\d+)|\.bak)?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Lists log files in <paramref name="logDir"/>, newest first. Current files
    /// rank above their rotated siblings; among rotated siblings the numeric
    /// suffix order applies (.1 above .2 above ...; .bak treated as oldest of the
    /// numeric set when present alongside numbers, otherwise newest of all).
    /// Returns an empty list when the directory does not exist.
    /// </summary>
    public static IReadOnlyList<RotatedLogFile> Discover(string logDir, IEnumerable<string>? additionalLogNames = null)
    {
        var result = new List<RotatedLogFile>();
        if (!Directory.Exists(logDir))
            return result;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var known in KnownLogNames)
            names.Add(known);
        if (additionalLogNames is not null)
            foreach (var extra in additionalLogNames)
                if (!string.IsNullOrWhiteSpace(extra))
                    names.Add(Path.GetFileName(extra));

        foreach (var fileName in names)
        {
            var fullPath = Path.Combine(logDir, fileName);
            if (!File.Exists(fullPath))
                continue;

            var info = new FileInfo(fullPath);
            result.Add(new RotatedLogFile(
                fileName,
                Path.GetFileNameWithoutExtension(fileName), // "startup" from "startup.log"
                IsRotated: false,
                RotationIndex: null,
                LastWriteUtc: new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
        }

        // Rotation siblings: scan the directory for anything matching <base>.log.<suffix>
        // whose base is one of the known/extra names.
        string[] directoryFiles;
        try
        {
            directoryFiles = Directory.GetFiles(logDir);
        }
        catch (Exception)
        {
            directoryFiles = [];
        }

        foreach (var fullPath in directoryFiles)
        {
            var fileName = Path.GetFileName(fullPath);
            if (names.Contains(fileName))
                continue;

            var match = RotationPattern.Match(fileName);
            if (!match.Success)
                continue;

            var baseName = match.Groups["base"].Value;
            var isKnownBase = false;
            foreach (var known in names)
            {
                var knownBase = Path.GetFileNameWithoutExtension(known); // "startup.log" -> "startup"
                if (string.Equals(baseName, knownBase, StringComparison.OrdinalIgnoreCase))
                {
                    isKnownBase = true;
                    break;
                }
            }

            if (!isKnownBase)
                continue;

            var indexGroup = match.Groups["index"];
            int? index = indexGroup.Success && int.TryParse(indexGroup.Value, out var parsedIndex)
                ? parsedIndex
                : null;

            var info = new FileInfo(fullPath);
            result.Add(new RotatedLogFile(
                fileName,
                baseName,
                IsRotated: true,
                RotationIndex: index,
                LastWriteUtc: new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
        }

        // Ordering: for each base, current file first, then rotated by numeric index
        // ascending (.1 newest), .bak last. Bases ordered by most recent write.
        return result
            .GroupBy(f => f.BaseName, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Max(f => f.LastWriteUtc))
            .SelectMany(g => g
                .OrderByDescending(f => f.IsRotated ? 0 : 1)
                .ThenBy(f => f.IsRotated
                    ? (f.RotationIndex ?? int.MaxValue)
                    : 0)
                .ThenByDescending(f => f.LastWriteUtc))
            .ToList();
    }
}