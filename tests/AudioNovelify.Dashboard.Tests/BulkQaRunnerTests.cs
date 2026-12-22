using System.Collections.Concurrent;
using AudioNovelify.Infrastructure.Qa;
using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.Dashboard.Tests;

/// <summary>
/// Bulk QA runner coverage: real tiny wavs through the real ChunkQaService,
/// bounded concurrency (never more than 4 simultaneous), and the combined
/// report JSON round-trip.
/// </summary>
public class BulkQaRunnerTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "an-bulkqa-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task RunAsync_flagsSilentAndClippedWavs_andPassesNormal()
    {
        // 1.0 s wavs; text sized to keep duration-vs-text sane (15 CPS).
        var normalPath = DashboardWavFixtures.Write(_dir, "chunk_0001.wav", DashboardFixtureKind.Normal, 1.0);
        var silentPath = DashboardWavFixtures.Write(_dir, "chunk_0002.wav", DashboardFixtureKind.Silent, 1.0);
        var clippedPath = DashboardWavFixtures.Write(_dir, "chunk_0003.wav", DashboardFixtureKind.Clipped, 1.0);
        var text = DashboardWavFixtures.TextForDuration(1.0);

        var runner = new BulkQaRunner();
        var report = await runner.RunAsync(
            7,
            [(1, normalPath), (2, silentPath), (3, clippedPath)],
            _ => text);

        Assert.Equal(7, report.ProjectId);
        Assert.Equal(3, report.TotalChunks);
        Assert.Equal(1, report.OkCount);
        Assert.True(report.FlagCount + report.ErrorCount >= 2,
            $"expected the silent and clipped wavs to be flagged, got ok={report.OkCount} flag={report.FlagCount} error={report.ErrorCount}");

        // The normal wav is clean; the other two carry reasons.
        var flagged = report.Flagged.ToDictionary(f => f.ChunkId);
        Assert.DoesNotContain(1, flagged.Keys);
        Assert.Contains(2, flagged.Keys);
        Assert.Contains(3, flagged.Keys);
        Assert.All(flagged.Values, f => Assert.NotEmpty(f.Flags));
    }

    [Fact]
    public async Task RunAsync_neverExceedsMaxConcurrency()
    {
        // 12 wavs; a QA service that records overlap would exceed the cap.
        var paths = Enumerable.Range(1, 12)
            .Select(i => DashboardWavFixtures.Write(_dir, $"chunk_{i:D4}.wav", DashboardFixtureKind.Normal, 0.2))
            .ToList();
        var text = DashboardWavFixtures.TextForDuration(0.2);

        var probe = new ConcurrencyProbeQa();
        var runner = new BulkQaRunner(probe);
        await runner.RunAsync(1, paths.Select((p, i) => (i + 1, p)).ToList(), _ => text, maxConcurrency: 4);

        Assert.True(probe.PeakConcurrent <= 4,
            $"peak concurrency was {probe.PeakConcurrent}, cap is 4");
        Assert.True(probe.PeakConcurrent >= 2,
            $"expected real parallelism (peak {probe.PeakConcurrent}); the runner serialized everything");
        Assert.Equal(12, probe.Completed);
    }

    [Fact]
    public async Task RunAsync_rejectsZeroConcurrency()
    {
        var runner = new BulkQaRunner();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => runner.RunAsync(1, [(1, "x.wav")], maxConcurrency: 0));
    }

    [Fact]
    public async Task WriteReportAsync_roundTripsThroughJson()
    {
        var report = DashboardMath.BuildBulkReport(
            3,
            new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero),
            [new BulkQaChunkResult(5, "chunk_0005.wav",
                new QaVerdict(QaStatus.Flag, ["HardClipping(run=5)"], 987.6))]);

        var path = Path.Combine(_dir, "qa", "combined.json");
        var written = await BulkQaRunner.WriteReportAsync(report, path);
        Assert.True(File.Exists(path));

        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\"chunkId\": 5", json); // camelCase, per app JSON options
        Assert.Contains("HardClipping", json);
        Assert.Equal(report.Flagged.Count, written.Flagged.Count);
        Assert.Equal(report.TotalChunks, written.TotalChunks);
    }

    /// <summary>QA double that tracks how many inspections overlap in time.</summary>
    private sealed class ConcurrencyProbeQa : IChunkInspector
    {
        private int _running;
        private readonly object _lock = new();

        public int PeakConcurrent { get; private set; }
        public int Completed;

        public QaVerdict Inspect(string wavPath, string? text, CancellationToken ct = default)
        {
            lock (_lock)
            {
                _running++;
                if (_running > PeakConcurrent) PeakConcurrent = _running;
            }

            try
            {
                Thread.Sleep(30); // hold the slot so overlap is observable
                return new QaVerdict(QaStatus.Ok, [], 1000);
            }
            finally
            {
                lock (_lock)
                {
                    _running--;
                    Completed++;
                }
            }
        }
    }
}