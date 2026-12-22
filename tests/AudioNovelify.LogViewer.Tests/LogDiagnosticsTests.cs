using AudioNovelify.LogViewer;
using Xunit;

namespace AudioNovelify.LogViewer.Tests;

public class LogDiagnosticsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

    private static LogEntry Error(string message, DateTimeOffset? ts = null, long offset = 0) =>
        new("error.log", offset, 1, ts, LogLevel.Error, "ERROR", message);

    private static LogEntry Info(string message, DateTimeOffset? ts = null, long offset = 0) =>
        new("startup.log", offset, 1, ts, LogLevel.Info, "", message);

    [Fact]
    public void CountsByLevel()
    {
        var entries = new[]
        {
            Error("boom 1", T0),
            Error("boom 2", T0.AddSeconds(1)),
            new LogEntry("error.log", 0, 1, T0.AddSeconds(2), LogLevel.Warn, "WARN", "careful"),
            Info("app started", T0.AddSeconds(3)),
        };

        var summary = LogDiagnostics.Summarize(entries);
        Assert.Equal(4, summary.TotalLines);
        Assert.Equal(2, summary.ErrorCount);
        Assert.Equal(1, summary.WarnCount);
        Assert.Equal(1, summary.InfoCount);
        Assert.Equal(T0, summary.FirstTimestamp);
        Assert.Equal(T0.AddSeconds(3), summary.LastTimestamp);
    }

    [Fact]
    public void ExtractsExceptionTypesWithCounts()
    {
        var entries = new[]
        {
            Error("System.IO.FileNotFoundException: missing a", T0),
            Error("System.IO.FileNotFoundException: missing b", T0.AddSeconds(1)),
            Error("System.Net.Http.HttpRequestError: timeout", T0.AddSeconds(2)),
        };

        var summary = LogDiagnostics.Summarize(entries);

        Assert.Equal(2, summary.Exceptions.Count);
        var fnf = summary.Exceptions.Single(e => e.ExceptionType == "System.IO.FileNotFoundException");
        Assert.Equal(2, fnf.Count);
        Assert.Equal(T0, fnf.FirstSeen);
        Assert.Equal(T0.AddSeconds(1), fnf.LastSeen);
        var http = summary.Exceptions.Single(e => e.ExceptionType == "System.Net.Http.HttpRequestError");
        Assert.Equal(1, http.Count);
    }

    [Fact]
    public void RepeatedErrorsAboveThresholdAreReported()
    {
        var entries = Enumerable.Range(0, 7)
            .Select(i => Error($"Cloud TTS unreachable (attempt {i})", T0.AddSeconds(i), offset: i))
            .ToArray();

        var summary = LogDiagnostics.Summarize(entries);
        var repeated = Assert.Single(summary.RepeatedErrors);
        Assert.Equal(7, repeated.Count);
        // Digits normalized so attempts collapse into one group.
        Assert.Contains("<n>", repeated.NormalizedMessage);

        // Below threshold: not reported.
        var few = Enumerable.Range(0, 5).Select(i => Error("only five", T0.AddSeconds(i), offset: i)).ToArray();
        Assert.Empty(LogDiagnostics.Summarize(few).RepeatedErrors);
    }

    [Fact]
    public void RepeatedErrorsCollapseVariantsWithDifferentIds()
    {
        var entries = Enumerable.Range(0, 6)
            .Select(i => Error($"Job {i} failed with trace 3f2504e0-4f89-11d3-9a0c-0305e82c3301", T0.AddSeconds(i), offset: i))
            .ToArray();

        var summary = LogDiagnostics.Summarize(entries);
        var repeated = Assert.Single(summary.RepeatedErrors);
        Assert.Equal(6, repeated.Count);
        // Guid.Empty normalizes to the hex-id form (all-hex runs collapse as ids).
        Assert.Contains("Job <n> failed", repeated.NormalizedMessage);
    }

    [Fact]
    public void WindowFromExcludesOlderEntries()
    {
        var entries = new[]
        {
            Error("old boom", T0),
            Error("new boom", T0.AddHours(5)),
        };

        var summary = LogDiagnostics.Summarize(entries, windowFrom: T0.AddHours(1));
        Assert.Equal(2, summary.TotalLines); // total counts everything read
        Assert.Equal(2, summary.ErrorCount); // level counts span all entries
        // The window bounds the time range reported by the summary.
        Assert.Equal(T0.AddHours(5), summary.FirstTimestamp);
        Assert.Equal(T0.AddHours(5), summary.LastTimestamp);
    }

    [Fact]
    public void LastFatalCapturedWithStackLines()
    {
        var entries = new[]
        {
            Error("earlier fatal", T0, offset: 0),
            Info("   at AudioNovelify.Core.Chunker.Run()", T0.AddSeconds(1), offset: 10),
            Error("final fatal", T0.AddSeconds(2), offset: 20),
            Info("   at System.Threading.ExecutionContext.Run()", T0.AddSeconds(3), offset: 30),
        };

        var summary = LogDiagnostics.Summarize(entries);
        Assert.NotNull(summary.LastFatal);
        Assert.Equal("final fatal", summary.LastFatal!.Message);
        Assert.Equal(T0.AddSeconds(2), summary.LastFatal.Timestamp);
        Assert.Contains("at AudioNovelify.Core.Chunker.Run()", summary.LastFatal.StackLines);
        Assert.Contains("at System.Threading.ExecutionContext.Run()", summary.LastFatal.StackLines);
    }

    [Fact]
    public void LastFatalIsNullWithoutErrors()
    {
        var summary = LogDiagnostics.Summarize([Info("all good", T0)]);
        Assert.Null(summary.LastFatal);
    }

    [Fact]
    public void NormalizationCollapsesDigitsGuidsAndHex()
    {
        Assert.Equal("job <n> failed at <h>",
            LogDiagnostics.Normalize("job 42 failed at 0x7FF6ABCD"));
        var guid = LogDiagnostics.Normalize($"trace 3f2504e0-4f89-11d3-9a0c-0305e82c3301 here");
        Assert.Equal("trace <id> here", guid);
    }

    [Fact]
    public void EmptyInputProducesEmptySummary()
    {
        var summary = LogDiagnostics.Summarize([]);
        Assert.Equal(0, summary.TotalLines);
        Assert.Empty(summary.Exceptions);
        Assert.Empty(summary.RepeatedErrors);
        Assert.Null(summary.LastFatal);
    }

    [Fact]
    public void ThresholdBelowTwoIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LogDiagnostics.Summarize([], repeatThreshold: 1));
    }

    [Fact]
    public void ExceptionCountsUseMostCommonFirst()
    {
        var entries = new[]
        {
            Error("System.Exception: rare", T0),
            Error("System.IO.IOException: common 1", T0.AddSeconds(1)),
            Error("System.IO.IOException: common 2", T0.AddSeconds(2)),
            Error("System.IO.IOException: common 3", T0.AddSeconds(3)),
        };

        var summary = LogDiagnostics.Summarize(entries);
        Assert.Equal("System.IO.IOException", summary.Exceptions[0].ExceptionType);
        Assert.Equal(3, summary.Exceptions[0].Count);
    }
}