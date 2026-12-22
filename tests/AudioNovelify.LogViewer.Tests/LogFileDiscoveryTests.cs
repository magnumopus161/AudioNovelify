using AudioNovelify.LogViewer;
using Xunit;

namespace AudioNovelify.LogViewer.Tests;

public class LogFileDiscoveryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "anldisc_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void MissingDirectoryIsEmptyNotNull()
    {
        var files = LogFileDiscovery.Discover(Path.Combine(_dir, "nope"));
        Assert.Empty(files);
    }

    [Fact]
    public void UnknownFilesAreIgnored()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "x");
        File.WriteAllText(Path.Combine(_dir, "startup.json"), "{}");
        File.WriteAllText(Path.Combine(_dir, "other.log"), "x");

        var files = LogFileDiscovery.Discover(_dir);
        Assert.Empty(files);
    }

    [Fact]
    public void AdditionalLogNamesArePickedUp()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "render.log"), "2026-12-22T00:00:00Z hi");
        File.WriteAllText(Path.Combine(_dir, "render.log.1"), "2026-12-21T00:00:00Z old");

        var files = LogFileDiscovery.Discover(_dir, ["render.log"]);
        Assert.Contains(files, f => f.FileName == "render.log" && !f.IsRotated);
        Assert.Contains(files, f => f.FileName == "render.log.1" && f.IsRotated && f.RotationIndex == 1);
        Assert.Equal(2, files.Count);
    }

    [Fact]
    public void BasesAreOrderedByMostRecentWrite()
    {
        Directory.CreateDirectory(_dir);
        var startup = Path.Combine(_dir, "startup.log");
        var error = Path.Combine(_dir, "error.log");
        File.WriteAllText(startup, "x");
        File.WriteAllText(error, "y");
        File.SetLastWriteTimeUtc(error, DateTime.UtcNow);
        File.SetLastWriteTimeUtc(startup, DateTime.UtcNow.AddHours(-1));

        var files = LogFileDiscovery.Discover(_dir);
        Assert.Equal("error.log", files[0].FileName); // most recently written base first
    }

    [Fact]
    public void CurrentFileRanksAboveRotationsWithinSameBase()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "startup.log"), "x");
        File.WriteAllText(Path.Combine(_dir, "startup.log.2"), "x");
        File.WriteAllText(Path.Combine(_dir, "startup.log.1"), "x");
        File.WriteAllText(Path.Combine(_dir, "startup.log.bak"), "x");

        var order = LogFileDiscovery.Discover(_dir)
            .Where(f => f.BaseName == "startup")
            .Select(f => f.FileName)
            .ToList();

        Assert.Equal(["startup.log", "startup.log.1", "startup.log.2", "startup.log.bak"], order);
    }
}