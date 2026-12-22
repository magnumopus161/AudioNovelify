using AudioNovelify.LogViewer;
using Xunit;

namespace AudioNovelify.LogViewer.Tests;

public class LogLineParserTests
{
    [Fact]
    public void ParsesRoundTripTimestampAndBareMessage()
    {
        // AppHost writes: $"{DateTimeOffset.UtcNow:O} {message}"
        var line = "2026-12-22T07:11:23.4567890+00:00 App started.";
        var entry = LogLineParser.Parse("startup.log", 0, 1, line);

        Assert.Equal(2026, entry.Timestamp!.Value.Year);
        Assert.Equal(22, entry.Timestamp.Value.Day);
        Assert.Equal(4567890, entry.Timestamp.Value.Ticks % TimeSpan.TicksPerSecond);
        Assert.Equal(TimeSpan.Zero, entry.Timestamp.Value.Offset);
        Assert.Equal(LogLevel.Info, entry.Level);
        Assert.Equal("App started.", entry.Message);
        Assert.Equal("startup.log", entry.File);
        Assert.Equal(0, entry.Offset);
        Assert.Equal(1, entry.LineNumber);
    }

    [Fact]
    public void ParsesErrorLevelWithColon()
    {
        var entry = LogLineParser.Parse("error.log", 0, 1,
            "2026-12-22T07:00:00Z ERROR: Render loop failed: boom");
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Equal("ERROR", entry.LevelTag);
        Assert.Equal("Render loop failed: boom", entry.Message);
    }

    [Fact]
    public void ParsesWarnVariantsCaseInsensitively()
    {
        var warn = LogLineParser.Parse("error.log", 0, 1, "2026-12-22 07:00:00 warn disk almost full");
        var warning = LogLineParser.Parse("error.log", 0, 2, "2026-12-22 07:00:01 WARNING disk almost full");
        Assert.Equal(LogLevel.Warn, warn.Level);
        Assert.Equal(LogLevel.Warn, warning.Level);
        Assert.Equal("disk almost full", warn.Message);
        Assert.Equal("disk almost full", warning.Message);
    }

    [Fact]
    public void ParsesBracketedTimestampAndLevel()
    {
        var entry = LogLineParser.Parse("error.log", 0, 1, "[2026-12-22T07:00:00.5Z] [ERROR] something broke");
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 7, 0, 0, 500, TimeSpan.Zero), entry.Timestamp);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Equal("something broke", entry.Message);
    }

    [Fact]
    public void ToleratesLinesWithoutTimestamp()
    {
        var entry = LogLineParser.Parse("startup.log", 120, 7, "   at AudioNovelify.Core.Chunker.Run()");
        Assert.Null(entry.Timestamp);
        Assert.Equal(LogLevel.Info, entry.Level);
        Assert.Equal("at AudioNovelify.Core.Chunker.Run()", entry.Message);
    }

    [Fact]
    public void ToleratesGarbageLines()
    {
        var entry = LogLineParser.Parse("startup.log", 0, 1, "\u0000\u0001 binary junk \u0002");
        Assert.Null(entry.Timestamp);
        Assert.Equal(LogLevel.Info, entry.Level);
        Assert.Contains("binary junk", entry.Message);
    }

    [Fact]
    public void FatalAndCriticalMapToErrorLevel()
    {
        Assert.Equal(LogLevel.Error, LogLineParser.Parse("x.log", 0, 1, "FATAL unhandled").Level);
        Assert.Equal(LogLevel.Error, LogLineParser.Parse("x.log", 0, 1, "CRITICAL: hardware gone").Level);
    }

    [Fact]
    public void SpaceSeparatedTimestampIsParsed()
    {
        // A bare timestamp without offset parses as local time when the writer's
        // format is ambiguous; the parse must still succeed and stay stable.
        var entry = LogLineParser.Parse("startup.log", 0, 1, "2026-12-22 07:11:23 App started.");
        Assert.NotNull(entry.Timestamp);
        Assert.Equal(22, entry.Timestamp!.Value.Day);
        Assert.Equal(7, entry.Timestamp.Value.Hour);
        Assert.Equal("App started.", entry.Message);
    }

    [Fact]
    public void LevelTagWithoutTimestampStillClassified()
    {
        var entry = LogLineParser.Parse("error.log", 0, 1, "ERROR something went wrong");
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Null(entry.Timestamp);
        Assert.Equal("something went wrong", entry.Message);
    }
}