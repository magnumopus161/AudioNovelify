using AudioNovelify.Infrastructure.Qa;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests.Qa;

public sealed class QaReportStoreTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "an-qastore-tests-" + Guid.NewGuid().ToString("N"));

    public QaReportStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private static QaVerdict Verdict(QaStatus status = QaStatus.Ok, params string[] flags) =>
        new(status, flags, 1234.5);

    [Fact]
    public async Task Append_persists_entries_and_reload_round_trips()
    {
        var store = new QaReportStore(_dir);

        await store.AppendAsync(Verdict(QaStatus.Flag, "TooShort"), chunkId: 7);
        await store.AppendAsync(Verdict(), chunkId: 3);

        var loaded = store.Load();
        Assert.Equal(2, loaded.Count);
        Assert.Equal(3, loaded[0].ChunkId); // ordered by chunk id
        Assert.Equal(7, loaded[1].ChunkId);
        Assert.Equal(QaStatus.Flag, loaded[1].Verdict.Status);
        Assert.Equal(new[] { "TooShort" }, loaded[1].Verdict.Flags);
        Assert.Equal(1234.5, loaded[1].Verdict.MeasuredDurationMs);
    }

    [Fact]
    public async Task Append_replaces_existing_entry_for_same_chunk()
    {
        var store = new QaReportStore(_dir);

        await store.AppendAsync(Verdict(QaStatus.Flag, "TooShort"), chunkId: 1);
        await store.AppendAsync(Verdict(), chunkId: 1);

        var loaded = store.Load();
        Assert.Single(loaded);
        Assert.Equal(QaStatus.Ok, loaded[0].Verdict.Status);
    }

    [Fact]
    public async Task Report_is_written_atomically_under_project_qa_dir()
    {
        var store = new QaReportStore(_dir);
        await store.AppendAsync(Verdict(), chunkId: 1);

        Assert.Equal(
            Path.Combine(_dir, "qa", "qa-report.json"),
            store.ReportPath);
        Assert.True(File.Exists(store.ReportPath));
        Assert.False(File.Exists(store.ReportPath + ".tmp"));

        var json = await File.ReadAllTextAsync(store.ReportPath);
        Assert.Contains("\"chunkId\": 1", json);
        Assert.Contains("\"status\": \"ok\"", json); // camelCase enums
    }

    [Fact]
    public void Load_returns_empty_when_no_report_exists()
    {
        var store = new QaReportStore(Path.Combine(_dir, "not-created-yet"));
        Assert.Empty(store.Load());
    }

    [Fact]
    public async Task Load_recovers_from_corrupt_report()
    {
        var store = new QaReportStore(_dir);
        Directory.CreateDirectory(Path.GetDirectoryName(store.ReportPath)!);
        await File.WriteAllTextAsync(store.ReportPath, "{ not valid json ]");

        Assert.Empty(store.Load());
    }
}
