using System.Text.Json;
using AudioNovelify.SoundStage;
using NAudio.Wave;
using Xunit;

namespace AudioNovelify.SoundStage.Tests;

public class AssetManagerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "audionovelify-assets-" + Guid.NewGuid().ToString("N"));

    public AssetManagerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private string WriteWav(string name, double seconds, double amplitude = 0.3)
    {
        var path = Path.Combine(_dir, name);
        ToneGenerator.WriteSineWave(path, new WaveFormat(44100, 16, 2), (int)(seconds * 1000), 440.0, amplitude);
        return path;
    }

    private void WriteManifest(params LibraryEntry[] entries) =>
        File.WriteAllText(Path.Combine(_dir, "manifest.json"),
            JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));

    // ---- listing ----

    [Fact]
    public void ListWavFiles_ReturnsSortedRelativePaths()
    {
        WriteWav("b.wav", 6);
        WriteWav("a.wav", 6);
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        WriteWav(Path.Combine("sub", "c.wav"), 6);
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "ignore me");

        var files = new AssetManager(_dir).ListWavFiles();
        Assert.Equal(new[] { "a.wav", "b.wav", "sub/c.wav" }, files);
    }

    [Fact]
    public void ListWavFiles_MissingDirectoryIsEmpty()
    {
        var mgr = new AssetManager(Path.Combine(_dir, "nope"));
        Assert.Empty(mgr.ListWavFiles());
    }

    // ---- validation ----

    [Fact]
    public void Validate_CleanSeededLibrary_IsClean()
    {
        SeedLibrary.Generate(_dir);
        var report = new AssetManager(_dir).Validate();
        Assert.True(report.IsClean, string.Join("; ", report.Issues.Select(i => i.ToString())));
        Assert.Equal(10, report.FileCount);
        Assert.Equal(10, report.ManifestEntryCount);
    }

    [Fact]
    public void Validate_CatchesCorruptFile()
    {
        WriteWav("good.wav", 6);
        File.WriteAllBytes(Path.Combine(_dir, "broken.wav"), "this is not a wav file at all".Select(c => (byte)c).ToArray());
        WriteManifest(new LibraryEntry("good.wav", new[] { "good" }, "CC0", ""));

        var report = new AssetManager(_dir).Validate();
        Assert.False(report.IsClean);
        Assert.Contains(report.Issues, i => i.Code == AssetIssueCodes.CorruptFile && i.File == "broken.wav");
    }

    [Fact]
    public void Validate_CatchesFileTooShort()
    {
        WriteWav("short.wav", 2); // below the 5 s floor
        WriteManifest(new LibraryEntry("short.wav", new[] { "shorty" }, "CC0", ""));

        var report = new AssetManager(_dir).Validate();
        Assert.Contains(report.Issues, i => i.Code == AssetIssueCodes.TooShort && i.File == "short.wav");
    }

    [Fact]
    public void Validate_CatchesMissingManifestEntry()
    {
        WriteWav("unlisted.wav", 6);

        var report = new AssetManager(_dir).Validate();
        Assert.Contains(report.Issues, i => i.Code == AssetIssueCodes.MissingManifestEntry && i.File == "unlisted.wav");
    }

    [Fact]
    public void Validate_CatchesEntryWithoutFile()
    {
        WriteManifest(new LibraryEntry("ghost.wav", new[] { "ghost" }, "CC0", ""));

        var report = new AssetManager(_dir).Validate();
        Assert.Contains(report.Issues, i => i.Code == AssetIssueCodes.MissingFile && i.File == "ghost.wav");
    }

    [Fact]
    public void Validate_CatchesDuplicateTags()
    {
        WriteWav("one.wav", 6);
        WriteWav("two.wav", 6);
        WriteManifest(
            new LibraryEntry("one.wav", new[] { "rain" }, "CC0", ""),
            new LibraryEntry("two.wav", new[] { "rain", "cafe" }, "CC0", ""));

        var report = new AssetManager(_dir).Validate();
        Assert.Contains(report.Issues, i => i.Code == AssetIssueCodes.DuplicateTags && i.File == "two.wav");
    }

    [Fact]
    public void Validate_CatchesMissingLicense()
    {
        WriteWav("nolic.wav", 6);
        WriteManifest(new LibraryEntry("nolic.wav", new[] { "nolic" }, "", ""));

        var report = new AssetManager(_dir).Validate();
        Assert.Contains(report.Issues, i => i.Code == AssetIssueCodes.MissingLicense);
    }

    // ---- import validation (pure) ----

    [Fact]
    public void ValidateImport_ValidWavWithCc0_IsOk()
    {
        var src = WriteWav("src.wav", 8);
        var result = AssetManager.ValidateImport(src, new[] { "rain" }, "CC0");
        Assert.True(result.Ok, string.Join("; ", result.Errors));
        Assert.Equal("src.wav", result.TargetFileName);
        Assert.InRange(result.DurationSeconds!.Value, 7.5, 8.5);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void ValidateImport_NonCc0RequiresAttribution()
    {
        var src = WriteWav("src.wav", 8);

        var missing = AssetManager.ValidateImport(src, new[] { "x" }, "CC-BY-4.0");
        Assert.False(missing.Ok);
        Assert.Contains(missing.Errors, e => e.Contains("attribution", StringComparison.OrdinalIgnoreCase));

        var withAttribution = AssetManager.ValidateImport(src, new[] { "x" }, "CC-BY-4.0", attribution: "Jane Doe");
        Assert.True(withAttribution.Ok, string.Join("; ", withAttribution.Errors));
    }

    [Fact]
    public void ValidateImport_EmptyLicenseIsRejected()
    {
        var src = WriteWav("src.wav", 8);
        var result = AssetManager.ValidateImport(src, new[] { "x" }, "");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("license", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidateImport_MissingTagsRejected()
    {
        var src = WriteWav("src.wav", 8);
        Assert.False(AssetManager.ValidateImport(src, Array.Empty<string>(), "CC0").Ok);
        Assert.False(AssetManager.ValidateImport(src, null, "CC0").Ok);
    }

    [Fact]
    public void ValidateImport_TooShortRejected()
    {
        var src = WriteWav("src.wav", 2);
        var result = AssetManager.ValidateImport(src, new[] { "x" }, "CC0");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("minimum", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidateImport_CorruptSourceRejected()
    {
        var src = Path.Combine(_dir, "corrupt.wav");
        File.WriteAllText(src, "not audio");
        var result = AssetManager.ValidateImport(src, new[] { "x" }, "CC0");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("decode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidateImport_NonWavExtensionRejected()
    {
        var src = Path.Combine(_dir, "clip.mp3");
        File.WriteAllBytes(src, new byte[10]);
        var result = AssetManager.ValidateImport(src, new[] { "x" }, "CC0");
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains(".wav", StringComparison.OrdinalIgnoreCase));
    }

    // ---- import commit ----

    [Fact]
    public void Import_CopiesFileAndAppendsManifest()
    {
        SeedLibrary.Generate(_dir); // existing manifest with 10 entries
        var src = WriteWav(Path.Combine(_dir, "staging", "user-rain.wav"), 9);

        var dest = new AssetManager(_dir).Import(
            src, new[] { "rain", "custom" }, "CC0", targetFileName: "user-rain.wav");

        Assert.True(File.Exists(dest));
        var manifest = new AssetManager(_dir).ReadManifest();
        Assert.Equal(11, manifest.Count);
        Assert.Contains(manifest, e => e.File == "user-rain.wav" && e.License == "CC0" && e.Tags.Contains("custom"));

        // The library now validates except for the intentional duplicate 'rain' tag.
        var report = new AssetManager(_dir).Validate();
        Assert.Contains(report.Issues, i => i.Code == AssetIssueCodes.DuplicateTags && i.File == "user-rain.wav");
    }

    [Fact]
    public void Import_InvalidInputThrowsAndWritesNothing()
    {
        var mgr = new AssetManager(_dir);
        var src = WriteWav("src.wav", 2); // too short

        Assert.Throws<InvalidDataException>(() => mgr.Import(src, new[] { "x" }, "CC0"));
        // Import must not copy the rejected source into the library root.
        Assert.Empty(mgr.ListWavFiles().Where(f => !f.Contains("src.wav", StringComparison.OrdinalIgnoreCase)));
        Assert.False(File.Exists(Path.Combine(_dir, "manifest.json")));
    }

    [Fact]
    public void Import_CanReplaceExistingEntryForSameFile()
    {
        WriteWav("a.wav", 6);
        WriteManifest(new LibraryEntry("a.wav", new[] { "old" }, "CC0", ""));
        var src = WriteWav("replacement.wav", 7);

        new AssetManager(_dir).Import(src, new[] { "new" }, "CC0", targetFileName: "a.wav");

        var manifest = new AssetManager(_dir).ReadManifest();
        Assert.Single(manifest);
        Assert.Equal(new[] { "new" }, manifest[0].Tags);
    }
}