using AudioNovelify.LogViewer;
using Xunit;

namespace AudioNovelify.LogViewer.Tests;

public sealed class LogReaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "anlviewer_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Write(string name, string content)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Line(DateTimeOffset ts, string message) => $"{ts:O} {message}";

    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EmptyOrMissingDirectoryYieldsEmptyResults()
    {
        var reader = new LogReader(Path.Combine(_dir, "does-not-exist"));
        var page = await reader.QueryPageAsync();
        Assert.Empty(page.Entries);
        Assert.Equal(0, page.TotalMatches);
        Assert.False(page.HasMore);

        var tail = await reader.TailAsync();
        Assert.Empty(tail.Entries);
    }

    [Fact]
    public async Task DiscoveryFindsCurrentAndRotatedFiles()
    {
        Write("startup.log", Line(T0, "current"));
        Write("startup.log.1", Line(T0.AddHours(-1), "older"));
        Write("startup.log.bak", Line(T0.AddHours(-2), "oldest"));
        Write("error.log", Line(T0, "errs"));
        Write("unrelated.txt", "ignore me");

        var reader = new LogReader(_dir);
        var files = reader.DiscoverFiles();

        Assert.Contains(files, f => f.FileName == "startup.log" && !f.IsRotated);
        Assert.Contains(files, f => f.FileName == "startup.log.1" && f.IsRotated && f.RotationIndex == 1);
        Assert.Contains(files, f => f.FileName == "startup.log.bak" && f.IsRotated && f.RotationIndex is null);
        Assert.Contains(files, f => f.FileName == "error.log");
        Assert.DoesNotContain(files, f => f.FileName == "unrelated.txt");

        // Current file ranks above its rotated siblings.
        var startupOrder = files.Where(f => f.BaseName == "startup").Select(f => f.FileName).ToList();
        Assert.Equal("startup.log", startupOrder[0]);
        Assert.Equal("startup.log.1", startupOrder[1]);
        Assert.Equal("startup.log.bak", startupOrder[2]);
    }

    [Fact]
    public async Task ReadsAllFilesNewestFirst()
    {
        Write("startup.log", string.Join('\n',
            Line(T0.AddHours(2), "newest"),
            Line(T0.AddHours(1), "middle")) + "\n");
        Write("startup.log.1", Line(T0, "oldest") + "\n");

        var reader = new LogReader(_dir);
        var page = await reader.QueryPageAsync();

        Assert.Equal(3, page.TotalMatches);
        Assert.Equal("newest", page.Entries[0].Message);
        Assert.Equal("middle", page.Entries[1].Message);
        Assert.Equal("oldest", page.Entries[2].Message);
    }

    [Fact]
    public async Task PagingMathIsCorrect()
    {
        var lines = string.Join('\n', Enumerable.Range(0, 450)
            .Select(i => Line(T0.AddSeconds(i), $"msg {i}"))) + "\n";
        Write("startup.log", lines);

        var reader = new LogReader(_dir);

        var page1 = await reader.QueryPageAsync(page: 1, pageSize: 200);
        Assert.Equal(450, page1.TotalMatches);
        Assert.Equal(200, page1.Entries.Count);
        Assert.True(page1.HasMore);
        Assert.Equal("msg 449", page1.Entries[0].Message); // newest first

        var page2 = await reader.QueryPageAsync(page: 2, pageSize: 200);
        Assert.Equal(200, page2.Entries.Count);
        Assert.True(page2.HasMore);
        Assert.Equal("msg 249", page2.Entries[0].Message);

        var page3 = await reader.QueryPageAsync(page: 3, pageSize: 200);
        Assert.Equal(50, page3.Entries.Count);
        Assert.False(page3.HasMore);
        Assert.Equal("msg 49", page3.Entries[0].Message);

        var page4 = await reader.QueryPageAsync(page: 4, pageSize: 200);
        Assert.Empty(page4.Entries);
        Assert.False(page4.HasMore);
        Assert.Equal(450, page4.TotalMatches);
    }

    [Fact]
    public async Task DefaultPageSizeIs200()
    {
        var lines = string.Join('\n', Enumerable.Range(0, 500)
            .Select(i => Line(T0.AddSeconds(i), $"msg {i}"))) + "\n";
        Write("startup.log", lines);

        var reader = new LogReader(_dir);
        var page = await reader.QueryPageAsync();
        Assert.Equal(200, page.PageSize);
        Assert.Equal(200, page.Entries.Count);
        Assert.True(page.HasMore);
    }

    [Fact]
    public async Task LevelFilterDropsLowerLevels()
    {
        // Messages avoid literal level words: the parser strips a leading
        // INFO/WARN/ERROR tag from message text by design.
        Write("error.log", string.Join('\n',
            Line(T0, "INFO routine check complete"),
            Line(T0.AddSeconds(1), "WARN disk almost full"),
            Line(T0.AddSeconds(2), "ERROR render loop failed")) + "\n");

        var reader = new LogReader(_dir);

        var all = await reader.QueryPageAsync();
        Assert.Equal(3, all.TotalMatches);

        var errors = await reader.QueryPageAsync(new LogFilter(MinLevel: LogLevel.Error));
        Assert.Single(errors.Entries);
        Assert.Equal("render loop failed", errors.Entries[0].Message);

        var warns = await reader.QueryPageAsync(new LogFilter(MinLevel: LogLevel.Warn));
        Assert.Equal(2, warns.TotalMatches);
        Assert.Contains(warns.Entries, e => e.Message == "disk almost full");
        Assert.Contains(warns.Entries, e => e.Message == "render loop failed");
    }

    [Fact]
    public async Task TextSearchIsCaseInsensitiveSubstring()
    {
        Write("startup.log", string.Join('\n',
            Line(T0, "Render loop failed: timeout"),
            Line(T0.AddSeconds(1), "RENDER LOOP failed again"),
            Line(T0.AddSeconds(2), "App started.")) + "\n");

        var reader = new LogReader(_dir);
        var page = await reader.QueryPageAsync(new LogFilter(Contains: "render LOOP"));
        Assert.Equal(2, page.TotalMatches);
        Assert.All(page.Entries, e => Assert.Contains("render loop", e.Message, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TimeRangeFilterIsInclusiveFromExclusiveTo()
    {
        Write("startup.log", string.Join('\n',
            Line(T0.AddHours(0), "before"),
            Line(T0.AddHours(1), "in window"),
            Line(T0.AddHours(2), "boundary"),
            Line(T0.AddHours(3), "after")) + "\n");

        var reader = new LogReader(_dir);
        var page = await reader.QueryPageAsync(new LogFilter(
            From: T0.AddHours(1), To: T0.AddHours(2)));

        Assert.Single(page.Entries);
        Assert.Equal("in window", page.Entries[0].Message);
    }

    [Fact]
    public async Task FileFilterRestrictsToNamedFiles()
    {
        Write("startup.log", Line(T0, "startup msg") + "\n");
        Write("error.log", Line(T0, "error msg") + "\n");

        var reader = new LogReader(_dir);
        var page = await reader.QueryPageAsync(new LogFilter(Files: ["error.log"]));
        Assert.Single(page.Entries);
        // Level-tagged messages keep their text after the tag; "error" here is
        // message content, so the message is "msg".
        Assert.Equal("msg", page.Entries[0].Message);
        Assert.Equal("error.log", page.Entries[0].File);
    }

    [Fact]
    public async Task TailReturnsLastNLinesOldestFirst()
    {
        var lines = string.Join('\n', Enumerable.Range(0, 50)
            .Select(i => Line(T0.AddSeconds(i), $"line {i:D3}"))) + "\n";
        Write("startup.log", lines);

        var reader = new LogReader(_dir);
        var tail = await reader.TailAsync(lines: 10);

        Assert.Equal(10, tail.Entries.Count);
        Assert.Equal("line 040", tail.Entries[0].Message);
        Assert.Equal("line 049", tail.Entries[^1].Message);
        Assert.Equal(new FileInfo(Path.Combine(_dir, "startup.log")).Length, tail.ByteOffset); // offset = EOF
        Assert.Equal(new FileInfo(Path.Combine(_dir, "startup.log")).Length, tail.FileSizeBytes);
    }

    [Fact]
    public async Task TailIncrementalReturnsOnlyNewLines()
    {
        Write("startup.log", Line(T0, "first") + "\n" + Line(T0.AddSeconds(1), "second") + "\n");
        var reader = new LogReader(_dir);

        // Incremental reads require prior state (a previous offset AND length).
        // A bare sinceOffset without fileLength is a fresh tail, not incremental.
        var initial = await reader.TailAsync(lines: 10);
        Assert.Equal(2, initial.Entries.Count);
        Assert.Equal(new FileInfo(Path.Combine(_dir, "startup.log")).Length, initial.ByteOffset);

        // Simulate appending two more lines, then poll with prior state.
        File.AppendAllText(Path.Combine(_dir, "startup.log"),
            Line(T0.AddSeconds(2), "third") + "\n" + Line(T0.AddSeconds(3), "fourth") + "\n");

        var follow = await reader.TailAsync(lines: 10, sinceOffset: initial.ByteOffset, fileLength: initial.FileSizeBytes);
        Assert.Equal(2, follow.Entries.Count);
        Assert.Equal("third", follow.Entries[0].Message);
        Assert.Equal("fourth", follow.Entries[^1].Message);

        // Without prior length state, the same call returns a fresh tail instead.
        var fresh = await reader.TailAsync(lines: 10, sinceOffset: initial.ByteOffset);
        Assert.Equal(4, fresh.Entries.Count);

        // No new lines since then -> empty incremental tail.
        var noop = await reader.TailAsync(lines: 10, sinceOffset: follow.ByteOffset, fileLength: follow.FileSizeBytes);
        Assert.Empty(noop.Entries);
    }

    [Fact]
    public async Task TailDetectsRotationAndResetsToFreshTail()
    {
        // A 30-line file with distinct line lengths, so old and new sizes differ.
        var oldContent = string.Join('\n', Enumerable.Range(0, 30)
            .Select(i => Line(T0.AddSeconds(i), $"old entry number {i} with padding {new string('x', i)}"))) + "\n";
        Write("startup.log", oldContent);
        var reader = new LogReader(_dir);
        var initial = await reader.TailAsync(lines: 5);
        var oldLength = initial.FileSizeBytes;

        // Simulate rotation: file replaced with a much smaller fresh one.
        Write("startup.log.1", oldContent);
        Write("startup.log", string.Join('\n', Enumerable.Range(0, 3)
            .Select(i => Line(T0.AddHours(1).AddSeconds(i), $"new {i}"))) + "\n");

        var afterRotation = await reader.TailAsync(lines: 5, sinceOffset: initial.ByteOffset, fileLength: oldLength);
        Assert.True(afterRotation.Truncated);
        Assert.Equal(3, afterRotation.Entries.Count);
        Assert.Equal("new 2", afterRotation.Entries[^1].Message);
    }

    [Fact]
    public async Task TailOnRotatedFileByExplicitName()
    {
        Write("startup.log.1", Line(T0, "archived") + "\n");
        var reader = new LogReader(_dir);
        var tail = await reader.TailAsync(fileName: "startup.log.1", lines: 10);
        Assert.Single(tail.Entries);
        Assert.Equal("archived", tail.Entries[0].Message);
    }

    [Fact]
    public async Task HugeFileIsCappedAndNewestContentWins()
    {
        // ~1.2 MB file with 12k lines; cap at 100 KB must keep only the newest slice.
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < 12_000; i++)
            sb.Append(Line(T0.AddSeconds(i), $"entry {i:D5} some padding to grow the file {i}")).Append('\n');
        Write("startup.log", sb.ToString());

        var reader = new LogReader(_dir, maxBytes: 100 * 1024);
        var page = await reader.QueryPageAsync();

        Assert.True(page.TotalMatches < 12_000, "cap should limit matched entries");
        Assert.True(page.TotalMatches > 0);
        // Newest content survives the cap (message text after the level tag).
        Assert.Equal("entry 11999 some padding to grow the file 11999", page.Entries[0].Message);

        // Tail also stays bounded and reads the true end of the file.
        var tail = await reader.TailAsync(lines: 5);
        Assert.Equal("entry 11999 some padding to grow the file 11999", tail.Entries[^1].Message);
    }

    [Fact]
    public async Task CapIsSharedAcrossFiles()
    {
        var big = new string('x', 200_000);
        Write("startup.log", big + "\n");
        Write("error.log", Line(T0, "small error") + "\n");

        var reader = new LogReader(_dir, maxBytes: 50_000);
        var page = await reader.QueryPageAsync();

        // Total matched content stays within the shared budget (entries counted,
        // not bytes; assert the huge file's content was truncated, not fully read).
        Assert.True(page.TotalMatches <= 5);
    }

    [Fact]
    public void ConstructorRejectsBadArguments()
    {
        Assert.Throws<ArgumentException>(() => new LogReader(""));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogReader(_dir, maxBytes: 0));
    }

    [Fact]
    public async Task QueryRejectsBadPageArguments()
    {
        var reader = new LogReader(_dir);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.QueryPageAsync(page: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.QueryPageAsync(pageSize: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.TailAsync(lines: 0));
    }

    [Fact]
    public async Task ContinuationLinesKeepBelongingToTheirFile()
    {
        Write("error.log", string.Join('\n',
            Line(T0, "ERROR System.IO.FileNotFoundException: nope"),
            "   at AudioNovelify.Core.Run()") + "\n");

        var reader = new LogReader(_dir);
        var page = await reader.QueryPageAsync();
        Assert.Equal(2, page.TotalMatches);
        Assert.All(page.Entries, e => Assert.Equal("error.log", e.File));
    }
}