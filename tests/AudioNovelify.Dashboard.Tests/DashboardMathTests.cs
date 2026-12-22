using AudioNovelify.CostStudio;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Qa;
using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.Dashboard.Tests;

/// <summary>
/// Pure DashboardMath coverage: counts, worst offenders, totals, headline.
/// No database, no files: snapshot records are built by hand.
/// </summary>
public class DashboardMathTests
{
    private static ScriptRow Row(string status) => new() { Status = status };

    [Fact]
    public void CountChunkStatuses_bucketsKnownStatuses()
    {
        var counts = DashboardMath.CountChunkStatuses(
        [
            Row("done"), Row("done"), Row("done"),
            Row("error"),
            Row("pending"), Row("pending"),
            Row("generating"),
            Row("weird"), Row(""),
        ]);

        Assert.Equal(3, counts.Done);
        Assert.Equal(1, counts.Error);
        Assert.Equal(2, counts.Pending);
        Assert.Equal(1, counts.Generating);
        Assert.Equal(2, counts.Other);
        Assert.Equal(9, counts.Total);
    }

    [Fact]
    public void CountChunkStatuses_emptyInput_isZero()
    {
        var counts = DashboardMath.CountChunkStatuses([]);
        Assert.Equal(0, counts.Total);
        Assert.Equal(new ChunkStatusCounts(0, 0, 0, 0, 0), counts);
    }

    [Fact]
    public void SummarizeQa_countsEachStatus()
    {
        var summary = DashboardMath.SummarizeQa(
        [
            Entry(1, QaStatus.Ok),
            Entry(2, QaStatus.Ok),
            Entry(3, QaStatus.Flag),
            Entry(4, QaStatus.Error),
            Entry(5, QaStatus.Skipped),
        ]);

        Assert.Equal(2, summary.Ok);
        Assert.Equal(1, summary.Flag);
        Assert.Equal(1, summary.Error);
        Assert.Equal(1, summary.Skipped);
        Assert.Equal(5, summary.Total);
    }

    [Fact]
    public void QaSummary_flagRate_countsFlagAndErrorOnly()
    {
        var summary = new QaSummary(5, 3, 1, 1); // total 10
        Assert.Equal(0.4, summary.FlagRate, 3); // (3+1)/10
    }

    [Fact]
    public void QaSummary_flagRate_emptyReport_isZeroNotNaN()
    {
        Assert.Equal(0.0, new QaSummary(0, 0, 0, 0).FlagRate);
    }

    [Fact]
    public void WorstQaOffenders_sortsByFlagCountThenChunkId_andIgnoresOk()
    {
        var snapshot = Snapshot(
            qaEntries:
            [
                Entry(7, QaStatus.Ok),
                Entry(3, QaStatus.Flag, "Clipping(1.00%)"),
                Entry(1, QaStatus.Flag, "HardClipping(run=5)", "SilenceAtEnd(400ms)"),
                Entry(9, QaStatus.Error, "UnreadableWav(IOException)"),
                Entry(5, QaStatus.Flag, "SilenceAtStart(350ms)"),
            ]);

        var worst = DashboardMath.WorstQaOffenders(snapshot, count: 10);

        Assert.Equal([1, 3, 5, 9], worst.Select(w => w.ChunkId)); // chunk 1 first (2 flags), then single-reason offenders by chunk id asc
        Assert.Equal(2, worst[0].ReasonCount);
        Assert.DoesNotContain(worst, w => w.ChunkId == 7); // Ok never surfaces
    }

    [Fact]
    public void WorstQaOffenders_respectsCountCap()
    {
        var entries = Enumerable.Range(1, 20)
            .Select(i => Entry(i, QaStatus.Flag, "SomeFlag"))
            .ToList();
        var worst = DashboardMath.WorstQaOffenders(Snapshot(qaEntries: entries), count: 3);
        Assert.Equal(3, worst.Count);
    }

    [Fact]
    public void DoneRatio_andTotalCost_andPipelineSpend()
    {
        var snapshot = Snapshot(
            chunks: new ChunkStatusCounts(5, 3, 1, 1, 0), // total 10
            cost: CostTotals(2.5),
            runs: [new PipelineRunEntry(1, "completed", "video", 0.75, DateTime.UtcNow),
                   new PipelineRunEntry(2, "failed", "tts", 1.25, DateTime.UtcNow)]);

        Assert.Equal(0.5, DashboardMath.DoneRatio(snapshot), 3);
        Assert.Equal(2.5, DashboardMath.TotalCost(snapshot), 3);
        Assert.Equal(2.0, DashboardMath.PipelineRunSpend(snapshot), 3);
    }

    [Fact]
    public void DoneRatio_emptyProject_isZeroNotNaN()
    {
        Assert.Equal(0.0, DashboardMath.DoneRatio(Snapshot(chunks: new ChunkStatusCounts(0, 0, 0, 0, 0))));
    }

    [Fact]
    public void Headline_containsCountsAndCost()
    {
        var snapshot = Snapshot(
            chunks: new ChunkStatusCounts(12, 3, 4, 1, 0),
            qa: new QaSummary(5, 2, 0, 1),
            cost: CostTotals(1.24));

        Assert.Equal("12/20 done - 3 error - QA 2/8 flagged - $1.24", DashboardMath.Headline(snapshot));
    }

    [Fact]
    public void BuildBulkReport_totalsAndFlaggedList()
    {
        var results = new List<BulkQaChunkResult>
        {
            new(1, "a.wav", Verdict(QaStatus.Ok, [])),
            new(2, "b.wav", Verdict(QaStatus.Flag, ["Clipping(1.00%)"])),
            new(3, "c.wav", Verdict(QaStatus.Error, ["UnreadableWav(IOException)"])),
            new(4, "d.wav", Verdict(QaStatus.Flag, ["SilenceAtEnd(400ms)", "SilenceAtStart(350ms)"])),
            new(5, "e.wav", Verdict(QaStatus.Skipped, [])),
        };

        var report = DashboardMath.BuildBulkReport(42, DateTimeOffset.UtcNow, results);

        Assert.Equal(42, report.ProjectId);
        Assert.Equal(5, report.TotalChunks);
        Assert.Equal(1, report.OkCount);
        Assert.Equal(2, report.FlagCount);
        Assert.Equal(1, report.ErrorCount);
        Assert.Equal(1, report.SkippedCount);
        Assert.Equal([4, 2, 3], report.Flagged.Select(f => f.ChunkId)); // most reasons first
    }

    [Fact]
    public void BuildBulkReport_allClean_hasEmptyFlagged()
    {
        var report = DashboardMath.BuildBulkReport(
            1, DateTimeOffset.UtcNow,
            [new BulkQaChunkResult(1, "a.wav", Verdict(QaStatus.Ok, []))]);
        Assert.Empty(report.Flagged);
    }

    // ---- helpers ----

    private static QaReportEntry Entry(int chunkId, QaStatus status, params string[] flags) =>
        new(chunkId, Verdict(status, flags), DateTimeOffset.UtcNow);

    private static QaVerdict Verdict(QaStatus status, IReadOnlyList<string> flags, double ms = 1000) =>
        new(status, flags, ms);

    private static CostTotals CostTotals(double total) =>
        new(total, 1, new Dictionary<string, double>(), new Dictionary<string, double>(), new Dictionary<string, double>());

    private static DashboardSnapshot Snapshot(
        ChunkStatusCounts? chunks = null,
        QaSummary? qa = null,
        IReadOnlyList<QaReportEntry>? qaEntries = null,
        CostTotals? cost = null,
        IReadOnlyList<PipelineRunEntry>? runs = null) =>
        new(
            1,
            "Test",
            chunks ?? new ChunkStatusCounts(0, 0, 0, 0, 0),
            qa ?? DashboardMath.SummarizeQa(qaEntries ?? []),
            qaEntries ?? [],
            0,
            0,
            cost ?? CostTotals(0),
            runs ?? []);
}