namespace AudioNovelify.LogViewer;

/// <summary>
/// Reads the app's log directory (StoragePaths pattern: startup.log and error.log
/// written directly under the data dir), with rotation awareness (.1/.bak siblings),
/// a total-read byte cap, level/text/time filtering, newest-first paging, and a
/// tail-follow API for incremental reads.
/// </summary>
public sealed class LogReader
{
    /// <summary>Total bytes read across all files in one query/diagnostics pass.</summary>
    public const long DefaultMaxBytes = 5 * 1024 * 1024; // 5 MB

    /// <summary>Default page size for <see cref="QueryPageAsync"/>.</summary>
    public const int DefaultPageSize = 200;

    /// <summary>Bytes scanned per file when computing a tail (bounded end-read).</summary>
    private const int TailScanChunk = 64 * 1024;

    private readonly string _logDir;
    private readonly long _maxBytes;
    private readonly IReadOnlyList<string> _additionalLogNames;

    public LogReader(
        string logDir,
        long maxBytes = DefaultMaxBytes,
        IEnumerable<string>? additionalLogNames = null)
    {
        if (string.IsNullOrWhiteSpace(logDir))
            throw new ArgumentException("Log directory is required.", nameof(logDir));
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "maxBytes must be positive.");

        _logDir = logDir;
        _maxBytes = maxBytes;
        _additionalLogNames = additionalLogNames is null
            ? []
            : additionalLogNames.ToList();
    }

    /// <summary>Log files the reader will consider, newest first.</summary>
    public IReadOnlyList<RotatedLogFile> DiscoverFiles() =>
        LogFileDiscovery.Discover(_logDir, _additionalLogNames);

    /// <summary>
    /// Returns one page of matching entries, newest first. All files sharing a
    /// logical name are read oldest-first (rotated siblings before the current
    /// file); a shared byte budget (<see cref="DefaultMaxBytes"/> by default)
    /// caps total reads. When a single file exceeds the remaining budget, its
    /// oldest bytes are skipped (the newest content wins).
    /// </summary>
    public Task<LogPage> QueryPageAsync(LogFilter? filter = null, int page = 1, int pageSize = DefaultPageSize, CancellationToken ct = default)
    {
        if (page < 1) throw new ArgumentOutOfRangeException(nameof(page));
        if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize));

        var matches = new List<LogEntry>();
        long budgetUsed = 0;

        foreach (var file in FilesToRead(filter))
        {
            ct.ThrowIfCancellationRequested();
            var remaining = _maxBytes - budgetUsed;
            if (remaining <= 0)
                break;

            var (entries, bytesRead) = ReadFileFiltered(file, filter, remaining);
            matches.AddRange(entries);
            budgetUsed += bytesRead;
        }

        // Newest first. Primary: timestamp descending. Secondary: within/across
        // files, greater byte offset = newer (files are append-only streams).
        matches.Sort(static (a, b) =>
        {
            if (a.Timestamp.HasValue && b.Timestamp.HasValue)
            {
                var cmp = b.Timestamp.Value.CompareTo(a.Timestamp.Value); // descending
                if (cmp != 0) return cmp;
            }
            else if (a.Timestamp.HasValue != b.Timestamp.HasValue)
            {
                // Timed entries rank above untimed ones (untimed are continuations
                // of the newest timed block in practice).
                return a.Timestamp.HasValue ? -1 : 1;
            }

            var fileCmp = string.CompareOrdinal(b.File, a.File);
            if (fileCmp != 0) return fileCmp;

            var offsetCmp = b.Offset.CompareTo(a.Offset);
            return offsetCmp != 0 ? offsetCmp : b.LineNumber.CompareTo(a.LineNumber);
        });

        var total = matches.Count;
        var skip = (page - 1) * (long)pageSize;
        var pageEntries = skip >= total
            ? []
            : matches.Skip((int)skip).Take(pageSize).ToList();

        return Task.FromResult(new LogPage(pageEntries, page, pageSize, total, skip + pageEntries.Count < total));
    }

    private IReadOnlyList<RotatedLogFile> FilesToRead(LogFilter? filter)
    {
        var files = DiscoverFiles();
        if (filter?.Files is { Count: > 0 })
        {
            var wanted = new HashSet<string>(filter.Files, StringComparer.OrdinalIgnoreCase);
            files = files.Where(f => wanted.Contains(f.FileName)).ToList();
        }

        // Rotated siblings hold older content: read them first so that when the
        // byte budget truncates, the newest content (current files) survives.
        return files
            .OrderBy(f => f.IsRotated ? 0 : 1)
            .ThenBy(f => f.IsRotated ? (f.RotationIndex ?? int.MaxValue) : 0)
            .ToList();
    }

    /// <summary>Reads one file under a byte budget. Returns matching entries and bytes consumed.</summary>
    private (IReadOnlyList<LogEntry> Entries, long BytesRead) ReadFileFiltered(
        RotatedLogFile file, LogFilter? filter, long budget)
    {
        var path = Path.Combine(_logDir, file.FileName);
        var results = new List<LogEntry>();
        long bytesRead = 0;

        long offset;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return (results, 0);

            // When over budget, skip the oldest bytes: read only the tail `budget` bytes.
            offset = info.Length > budget ? info.Length - budget : 0;
        }
        catch (Exception)
        {
            return (results, 0);
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (offset > 0)
                stream.Seek(offset, SeekOrigin.Begin);

            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            // Account for actual stream position, not recomputed line bytes: files
            // may use bare \n line endings, and a mid-file seek may land on a
            // partial first line. Position-based accounting keeps offsets exact
            // and the byte budget honest.
            while ((line = reader.ReadLine()) is not null)
            {
                // The newline before this line was consumed by the previous
                // ReadLine; only the line's own bytes are subtracted here.
                var lineStart = stream.Position - System.Text.Encoding.UTF8.GetByteCount(line);
                if (lineStart < 0) lineStart = offset; // first partial line after a mid-file seek

                if (bytesRead + (stream.Position - lineStart) > budget)
                    break; // would exceed the cap; stop cleanly

                bytesRead += (int)(stream.Position - lineStart);
                // Line numbers are best-effort when starting mid-file (0 means
                // "somewhere in this file"); byte offsets stay exact.
                var entry = LogLineParser.Parse(file.FileName, lineStart, lineNumber: 0, line);
                if (MatchesFilter(entry, filter))
                    results.Add(entry);

                if (bytesRead >= budget)
                    break;
            }
        }
        catch (IOException)
        {
            // File vanished or was locked mid-read; return what we have.
        }

        return (results, bytesRead);
    }

    private static bool MatchesFilter(LogEntry entry, LogFilter? filter)
    {
        if (filter is null) return true;

        // MinLevel is a severity floor (Info < Warn < Error): keep entries at
        // or above it. MinLevel=Error keeps errors only; MinLevel=Info keeps all.
        if (filter.MinLevel is { } min && entry.Level < min)
            return false;

        if (!string.IsNullOrEmpty(filter.Contains) &&
            !entry.Message.Contains(filter.Contains, StringComparison.OrdinalIgnoreCase))
            return false;

        if (filter.From is { } from)
        {
            if (entry.Timestamp is not { } ts || ts < from)
                return false;
        }

        if (filter.To is { } to)
        {
            if (entry.Timestamp is not { } tsTo || tsTo >= to)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Tail-follow read. Without prior state (first call, or after rotation/truncation
    /// is detected) it returns the last <paramref name="lines"/> lines of the target
    /// file, oldest first. For incremental polling, pass the previous call's
    /// <see cref="LogTail.ByteOffset"/> as <paramref name="sinceOffset"/> and its
    /// <see cref="LogTail.FileSizeBytes"/> as <paramref name="fileLength"/>: only
    /// bytes appended since then are returned. If the file shrank or was replaced
    /// (rotation), state is ignored and a fresh tail is returned with
    /// <see cref="LogTail.Truncated"/> set.
    /// </summary>
    public Task<LogTail> TailAsync(
        string? fileName = null,
        int lines = DefaultPageSize,
        long sinceOffset = 0,
        long? fileLength = null,
        CancellationToken ct = default)
    {
        if (lines < 1) throw new ArgumentOutOfRangeException(nameof(lines));

        // Discover every candidate (including any not yet written to disk) so an
        // explicitly named file still tails even if discovery would skip it.
        var files = DiscoverFiles();
        RotatedLogFile? target;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            target = files.FirstOrDefault(f => !f.IsRotated);
        }
        else
        {
            var name = Path.GetFileName(fileName);
            target = files.FirstOrDefault(f => string.Equals(f.FileName, name, StringComparison.OrdinalIgnoreCase));
            if (target is null && File.Exists(Path.Combine(_logDir, name)))
            {
                // Undiscovered but present (e.g. a name outside the known set):
                // honor the explicit request.
                var info = new FileInfo(Path.Combine(_logDir, name));
                target = new RotatedLogFile(
                    name,
                    Path.GetFileNameWithoutExtension(name),
                    IsRotated: name.Contains(".log.", StringComparison.OrdinalIgnoreCase),
                    RotationIndex: null,
                    LastWriteUtc: new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
            }
        }

        if (target is null)
            return Task.FromResult(new LogTail([], fileName ?? string.Empty, 0, 0, Truncated: false));

        var path = Path.Combine(_logDir, target.FileName);
        long length;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return Task.FromResult(new LogTail([], target.FileName, 0, 0, Truncated: false));
            length = info.Length;
        }
        catch (Exception)
        {
            return Task.FromResult(new LogTail([], target.FileName, 0, 0, Truncated: false));
        }

        // Rotation/truncation detection: an offset past EOF means the file was
        // replaced or shrank (rotation). Appends between polls are the normal
        // case, so size equality is NOT required: a larger file simply returns
        // the appended bytes, an equal size returns nothing new.
        var stateInvalid = fileLength.HasValue && sinceOffset > length;
        var incremental = !stateInvalid && fileLength.HasValue && sinceOffset > 0;

        try
        {
            if (incremental)
            {
                var tail = ReadFromOffset(path, target.FileName, sinceOffset, length, lines);
                return Task.FromResult(tail with { Truncated = stateInvalid });
            }

            var fresh = ReadTailLines(path, target.FileName, length, lines);
            // Stale recorded state (offset past EOF): the fresh tail is valid but
            // the caller's previous state no longer applies.
            return Task.FromResult(fresh with { Truncated = stateInvalid });
        }
        catch (IOException)
        {
            return Task.FromResult(new LogTail([], target.FileName, 0, length, Truncated: true));
        }
        finally
        {
            ct.ThrowIfCancellationRequested();
        }
    }

    private static LogTail ReadFromOffset(string path, string fileName, long sinceOffset, long length, int lines)
    {
        var tail = new List<LogEntry>();
        // Read the appended range [sinceOffset, length) in one bounded read and
        // split on \n only: StreamReader.ReadLine() also strips bare \r, which
        // would desync byte-offset accounting. The app writers terminate lines
        // with \n on all platforms.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(sinceOffset, SeekOrigin.Begin);
        var available = length - sinceOffset;
        var buffer = new byte[available];
        var read = 0;
        while (read < available)
        {
            var got = stream.Read(buffer, read, (int)(available - read));
            if (got <= 0) break;
            read += got;
        }

        var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        var parts = text.Split('\n');
        // Split yields a trailing empty part when the text ends with '\n'; that
        // is not a line. Only '\n'-terminated parts count as lines; a final
        // unterminated part is incomplete and left for the next poll.
        var completeCount = text.Length == 0 ? 0 : parts.Length - 1;
        long consumed = sinceOffset;
        long lineNumber = 0;
        for (var i = 0; i < completeCount; i++)
        {
            var line = parts[i].TrimEnd('\r');
            var entryOffset = consumed;
            consumed += System.Text.Encoding.UTF8.GetByteCount(parts[i]) + 1; // +1 for \n
            lineNumber++;
            tail.Add(LogLineParser.Parse(fileName, entryOffset, lineNumber, line));
            if (tail.Count > lines)
                tail.RemoveAt(0);
        }

        // consumed now points at the first byte after the last complete line;
        // a trailing incomplete line stays unconsumed for the next poll.
        return new LogTail(tail, fileName, consumed, length, Truncated: false);
    }

    private static LogTail ReadTailLines(string path, string fileName, long length, int lines)
    {
        // Bounded end-read: scan the last TailScanChunk bytes, split on \n only
        // (StreamReader.ReadLine() would also strip bare \r and desync offsets).
        var scanStart = Math.Max(0, length - TailScanChunk);
        byte[] buffer;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var span = length - scanStart;
            buffer = new byte[span];
            stream.Seek(scanStart, SeekOrigin.Begin);
            var read = 0;
            while (read < span)
            {
                var got = stream.Read(buffer, read, (int)(span - read));
                if (got <= 0) break;
                read += got;
            }
        }

        var text = System.Text.Encoding.UTF8.GetString(buffer);
        var parts = text.Split('\n');
        // Split yields a trailing empty part when the text ends with '\n'; that
        // is not a line. Count only parts that were terminated by a '\n'; a
        // final unterminated part is an incomplete line left for the next poll.
        var partCount = text.Length == 0 ? 0 : parts.Length - 1;

        var entries = new List<LogEntry>();
        long lineNumber = 0;
        // Absolute offset of parts[i]: when the scan starts mid-file, parts[0]
        // is a possible fragment and parts[1] starts exactly at the next newline.
        long consumed = scanStart;
        // When the scan starts mid-file the first part may be a fragment of a
        // longer line; drop it so the tail never contains a half line.
        var startIndex = scanStart > 0 ? 1 : 0;
        if (startIndex == 1 && partCount > 0)
            consumed += System.Text.Encoding.UTF8.GetByteCount(parts[0]) + 1; // skip fragment + its \n

        for (var i = startIndex; i < partCount; i++)
        {
            var line = parts[i].TrimEnd('\r');
            var lineBytes = System.Text.Encoding.UTF8.GetByteCount(parts[i]) + 1; // +1 for \n

            lineNumber++;
            entries.Add(LogLineParser.Parse(fileName, consumed, lineNumber, line));
            if (entries.Count > lines)
                entries.RemoveAt(0);

            consumed += lineBytes;
        }

        // ByteOffset: after the last line seen, so the next incremental poll
        // never replays lines. When the file's last line lacks a trailing '\n'
        // the partial text stays unconsumed (partCount excludes it), and the
        // next poll picks it up once terminated.
        var endOffset = Math.Min(consumed, length);
        return new LogTail(entries, fileName, endOffset, length, Truncated: false);
    }

}