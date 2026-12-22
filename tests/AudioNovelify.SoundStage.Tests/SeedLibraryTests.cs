using System.Text.Json;
using AudioNovelify.SoundStage;
using NAudio.Wave;
using Xunit;

namespace AudioNovelify.SoundStage.Tests;

public class SeedLibraryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "audionovelify-seed-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    // ---- generation ----

    [Fact]
    public void Generate_WritesAllMoodAndAmbienceFiles()
    {
        var entries = SeedLibrary.Generate(_dir);

        Assert.Equal(10, entries.Count); // 6 moods + 4 ambiences
        foreach (var spec in SeedLibrary.MoodBeds)
            Assert.True(File.Exists(Path.Combine(_dir, spec.FileName)), $"missing {spec.FileName}");
        foreach (var spec in SeedLibrary.AmbienceBeds)
            Assert.True(File.Exists(Path.Combine(_dir, spec.FileName)), $"missing {spec.FileName}");
        Assert.True(File.Exists(Path.Combine(_dir, SeedLibrary.ManifestFileName)));
    }

    [Theory]
    [InlineData(SceneMood.Tense)]
    [InlineData(SceneMood.Wholesome)]
    [InlineData(SceneMood.Battle)]
    [InlineData(SceneMood.Melancholy)]
    [InlineData(SceneMood.Festival)]
    [InlineData(SceneMood.Night)]
    public void Generate_EveryMoodBedIsValidWavWithDurationInTolerance(SceneMood mood)
    {
        SeedLibrary.Generate(_dir);
        var spec = SeedLibrary.MoodBeds.First(s => s.Mood == mood);
        var path = Path.Combine(_dir, spec.FileName);

        using var reader = new AudioFileReader(path);
        Assert.Equal(SeedLibrary.Format.SampleRate, reader.WaveFormat.SampleRate);
        Assert.Equal(2, reader.WaveFormat.Channels);
        // NAudio's AudioFileReader decodes PCM16 to 32-bit float; the file on
        // disk is 16-bit PCM, so check the container header directly.
        using var header = new WaveFileReader(path);
        Assert.Equal(16, header.WaveFormat.BitsPerSample);
        Assert.Equal(WaveFormatEncoding.Pcm, header.WaveFormat.Encoding);
        Assert.Equal(SeedLibrary.Format.SampleRate, header.WaveFormat.SampleRate);
        Assert.Equal(2, header.WaveFormat.Channels);
        var seconds = reader.TotalTime.TotalSeconds;
        Assert.InRange(seconds, SeedLibrary.MinDurationSeconds - 0.5, SeedLibrary.MaxDurationSeconds + 0.5);
        Assert.InRange(seconds, spec.DurationSeconds - 0.5, spec.DurationSeconds + 0.5);
    }

    [Theory]
    [InlineData("rain")]
    [InlineData("cafe")]
    [InlineData("forest")]
    [InlineData("school")]
    public void Generate_EveryAmbienceBedIsValidWavWithDurationInTolerance(string ambience)
    {
        SeedLibrary.Generate(_dir);
        var spec = SeedLibrary.AmbienceBeds.First(s => s.Name == ambience);
        var path = Path.Combine(_dir, spec.FileName);

        using var reader = new AudioFileReader(path);
        Assert.Equal(2, reader.WaveFormat.Channels);
        var seconds = reader.TotalTime.TotalSeconds;
        Assert.InRange(seconds, SeedLibrary.MinDurationSeconds, SeedLibrary.MaxDurationSeconds);
        Assert.InRange(seconds, spec.DurationSeconds - 0.5, spec.DurationSeconds + 0.5);
    }

    [Theory]
    [InlineData("mood-tense.wav")]
    [InlineData("mood-wholesome.wav")]
    [InlineData("mood-battle.wav")]
    [InlineData("mood-melancholy.wav")]
    [InlineData("mood-festival.wav")]
    [InlineData("mood-night.wav")]
    [InlineData("amb-rain.wav")]
    [InlineData("amb-cafe.wav")]
    [InlineData("amb-forest.wav")]
    [InlineData("amb-school.wav")]
    public void Generate_BedsAreNotSilent(string fileName)
    {
        SeedLibrary.Generate(_dir);
        var bytes = File.ReadAllBytes(Path.Combine(_dir, fileName));
        var nonzero = false;
        for (var i = 44; i < Math.Min(bytes.Length, 244_044); i += 2)
        {
            if (bytes[i] != 0 || bytes[i + 1] != 0) { nonzero = true; break; }
        }
        Assert.True(nonzero, $"{fileName} appears to be silent.");
    }

    [Fact]
    public void SynthesizeMoodBed_IsDeterministic()
    {
        var a = SeedLibrary.SynthesizeMoodBed(SceneMood.Battle);
        var b = SeedLibrary.SynthesizeMoodBed(SceneMood.Battle);
        Assert.Equal(a, b);
    }

    [Fact]
    public void SynthesizeMoodBed_RejectsUnseededMoods()
    {
        Assert.Throws<ArgumentException>(() => SeedLibrary.SynthesizeMoodBed(SceneMood.None));
        Assert.Throws<ArgumentException>(() => SeedLibrary.SynthesizeMoodBed(SceneMood.Mystery));
    }

    [Fact]
    public void SynthesizeAmbienceBed_RejectsUnknownNames()
    {
        Assert.Throws<ArgumentException>(() => SeedLibrary.SynthesizeAmbienceBed("blizzard"));
    }

    // ---- manifest ----

    [Fact]
    public void Manifest_RoundTripsThroughMoodLibrary()
    {
        SeedLibrary.Generate(_dir);
        var library = MoodLibrary.Load(_dir);

        // Every seeded mood resolves; every seeded ambience resolves.
        foreach (var spec in SeedLibrary.MoodBeds)
        {
            var resolved = library.ResolveMood(spec.Mood);
            Assert.NotNull(resolved);
            Assert.EndsWith(spec.FileName, resolved);
            Assert.True(File.Exists(resolved));
        }
        foreach (var spec in SeedLibrary.AmbienceBeds)
        {
            var resolved = library.ResolveAmbience(spec.Name);
            Assert.NotNull(resolved);
            Assert.EndsWith(spec.FileName, resolved);
        }
    }

    [Fact]
    public void Manifest_EntriesCarrySyntheticLicensing()
    {
        var entries = SeedLibrary.Generate(_dir);
        Assert.All(entries, e =>
        {
            Assert.Equal("synthetic-CC0", e.License);
            Assert.Equal("generated", e.Attribution);
            Assert.NotEmpty(e.Tags);
        });

        // On-disk manifest matches the returned entries.
        var onDisk = JsonSerializer.Deserialize<List<LibraryEntry>>(
            File.ReadAllText(Path.Combine(_dir, SeedLibrary.ManifestFileName)));
        Assert.NotNull(onDisk);
        Assert.Equal(entries.Count, onDisk.Count);
        Assert.Equal(entries.Select(e => e.File).OrderBy(f => f), onDisk.Select(e => e.File).OrderBy(f => f));
    }

    [Fact]
    public void Generate_IsIdempotent()
    {
        var first = SeedLibrary.Generate(_dir);
        var second = SeedLibrary.Generate(_dir);
        Assert.Equal(first.Count, second.Count);
        Assert.Equal(first.Select(e => e.File), second.Select(e => e.File));
    }
}