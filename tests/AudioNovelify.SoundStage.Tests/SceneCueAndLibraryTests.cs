using System.Text.Json;
using AudioNovelify.SoundStage;
using Xunit;

namespace AudioNovelify.SoundStage.Tests;

public class SceneCueParseTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Parse_FullCue_ReadsAllFields()
    {
        var el = Parse("""
            { "mood": "battle", "ambience": "rain", "moodIntensity": 0.8,
              "sfx": [ { "key": "thunder", "offsetMs": 1200, "gainDb": -3 } ] }
            """);
        var cue = SceneCue.Parse(el);
        Assert.Equal(SceneMood.Battle, cue.Mood);
        Assert.Equal("rain", cue.Ambience);
        Assert.Equal(0.8, cue.MoodIntensity, 3);
        var ev = Assert.Single(cue.Sfx);
        Assert.Equal("thunder", ev.AssetKey);
        Assert.Equal(1200, ev.OffsetMs);
        Assert.Equal(-3.0, ev.GainDb, 3);
    }

    [Fact]
    public void Parse_UnknownMood_FallsBackToPrevious()
    {
        var cue = SceneCue.Parse(Parse("""{ "mood": "spaghetti" }"""), SceneMood.Night, "forest");
        Assert.Equal(SceneMood.Night, cue.Mood);
        Assert.Equal("forest", cue.Ambience);
    }

    [Fact]
    public void Parse_SameKeyword_InheritsPrevious()
    {
        var cue = SceneCue.Parse(Parse("""{ "mood": "same", "ambience": "same" }"""), SceneMood.Tense, "cafe");
        Assert.Equal(SceneMood.Tense, cue.Mood);
        Assert.Equal("cafe", cue.Ambience);
    }

    [Fact]
    public void Parse_AmbienceNone_ClearsAmbience()
    {
        var cue = SceneCue.Parse(Parse("""{ "ambience": "none" }"""), SceneMood.None, "rain");
        Assert.Null(cue.Ambience);
    }

    [Fact]
    public void Parse_NegativeOffset_ClampedToZero()
    {
        var cue = SceneCue.Parse(Parse("""{ "sfx": [ { "key": "bell", "offsetMs": -50 } ] }"""));
        Assert.Equal(0, Assert.Single(cue.Sfx).OffsetMs);
    }

    [Fact]
    public void Parse_MissingSfxKey_Dropped()
    {
        var cue = SceneCue.Parse(Parse("""{ "sfx": [ { "offsetMs": 10 }, "junk", 42 ] }"""));
        Assert.Empty(cue.Sfx);
    }

    [Fact]
    public void Parse_NonObjectElement_ReturnsNone()
    {
        var cue = SceneCue.Parse(JsonDocument.Parse("null").RootElement);
        Assert.Equal(SceneMood.None, cue.Mood);
        Assert.Null(cue.Ambience);
        Assert.Empty(cue.Sfx);
    }

    [Fact]
    public void None_IsVoiceOnly()
    {
        Assert.Equal(SceneMood.None, SceneCue.None.Mood);
        Assert.Null(SceneCue.None.Ambience);
        Assert.Empty(SceneCue.None.Sfx);
    }
}

public class MoodLibraryTests : IDisposable
{
    private readonly string _dir;

    public MoodLibraryTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "soundstage-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private void WriteManifest(string json) =>
        File.WriteAllText(Path.Combine(_dir, "manifest.json"), json);

    [Fact]
    public void Load_ResolvesMoodAmbienceAndSfx()
    {
        ToneGenerator.WriteSilence(Path.Combine(_dir, "mood", "tense.wav"), 100);
        ToneGenerator.WriteSilence(Path.Combine(_dir, "ambience", "rain.wav"), 100);
        ToneGenerator.WriteSilence(Path.Combine(_dir, "sfx", "bell.wav"), 100);
        WriteManifest("""
            [
              { "file": "mood/tense.wav", "tags": ["tense"], "license": "CC0", "attribution": "" },
              { "file": "ambience/rain.wav", "tags": ["rain"], "license": "CC0", "attribution": "" },
              { "file": "sfx/bell.wav", "tags": ["sfx", "bell"], "license": "CC0", "attribution": "" }
            ]
            """);

        var lib = MoodLibrary.Load(_dir);
        Assert.NotNull(lib.ResolveMood(SceneMood.Tense));
        Assert.NotNull(lib.ResolveAmbience("rain"));
        Assert.NotNull(lib.ResolveSfx("bell"));
        Assert.Null(lib.ResolveMood(SceneMood.None));
    }

    [Fact]
    public void Load_MissingEntry_ResolvesNull()
    {
        WriteManifest("[]");
        var lib = MoodLibrary.Load(_dir);
        Assert.Null(lib.ResolveMood(SceneMood.Battle));
        Assert.Null(lib.ResolveAmbience("cafe"));
        Assert.Null(lib.ResolveSfx("thunder"));
    }

    [Fact]
    public void Load_EntryWithoutFileOnDisk_ResolvesNull()
    {
        WriteManifest("""
            [ { "file": "mood/night.wav", "tags": ["night"], "license": "CC0", "attribution": "" } ]
            """);
        var lib = MoodLibrary.Load(_dir);
        Assert.Null(lib.ResolveMood(SceneMood.Night)); // manifest entry, no file
    }

    [Fact]
    public void Load_NonCc0WithoutAttribution_Throws()
    {
        WriteManifest("""
            [ { "file": "mood/tense.wav", "tags": ["tense"], "license": "CC-BY-4.0", "attribution": "" } ]
            """);
        Assert.Throws<InvalidOperationException>(() => MoodLibrary.Load(_dir));
    }

    [Fact]
    public void Load_NonCc0WithAttribution_Loads_AndAppearsInCredits()
    {
        ToneGenerator.WriteSilence(Path.Combine(_dir, "mood", "tense.wav"), 100);
        WriteManifest("""
            [ { "file": "mood/tense.wav", "tags": ["tense"], "license": "CC-BY-4.0",
                "attribution": "Kevin MacLeod (incompetech.com), CC BY 4.0",
                "sourceUrl": "https://incompetech.com" } ]
            """);
        var lib = MoodLibrary.Load(_dir);
        Assert.NotNull(lib.ResolveMood(SceneMood.Tense));
        var credits = lib.DistinctAttributions();
        Assert.Contains("Kevin MacLeod (incompetech.com), CC BY 4.0", credits);
    }

    [Fact]
    public void Load_NoManifestFile_LoadsEmpty()
    {
        var lib = MoodLibrary.Load(_dir);
        Assert.Null(lib.ResolveMood(SceneMood.Tense));
        Assert.Empty(lib.DistinctAttributions());
    }
}