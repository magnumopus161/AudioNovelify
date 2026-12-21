using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Core.Tests;

public sealed class VoicePackTests
{
    private static VoicePack SamplePack() => new()
    {
        Version = VoicePack.CurrentVersion,
        Name = "Book One Cast",
        Entries =
        [
            new VoicePackEntry
            {
                Name = "ELENA",
                Voice = "Bella",
                ReferenceWavHint = @"C:\voices\elena.wav",
                EmotionProfilePresets = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["fear"] = "whisper-soft",
                    ["anger"] = "sharp-loud",
                },
                VisualDescription = "Young mage, silver hair.",
                Aliases = ["Lena", "E. Thorne"],
            },
            new VoicePackEntry
            {
                Name = "NARRATOR",
                Voice = "Ryan",
            },
        ],
    };

    [Fact]
    public void RoundTrip_preserves_every_field()
    {
        var pack = SamplePack();

        var restored = VoicePack.FromJson(pack.ToJson());

        Assert.Equal(pack.Version, restored.Version);
        Assert.Equal(pack.Name, restored.Name);
        Assert.Equal(pack.Entries.Count, restored.Entries.Count);

        var elena = restored.Entries.Single(e => e.Name == "ELENA");
        Assert.Equal("Bella", elena.Voice);
        Assert.Equal(@"C:\voices\elena.wav", elena.ReferenceWavHint);
        Assert.Equal("whisper-soft", elena.EmotionProfilePresets["fear"]);
        Assert.Equal("sharp-loud", elena.EmotionProfilePresets["anger"]);
        Assert.Equal("Young mage, silver hair.", elena.VisualDescription);
        Assert.Equal(["Lena", "E. Thorne"], elena.Aliases);

        var narrator = restored.Entries.Single(e => e.Name == "NARRATOR");
        Assert.Equal("Ryan", narrator.Voice);
        Assert.Null(narrator.VisualDescription);
    }

    [Fact]
    public void RoundTrip_preset_lookup_is_case_insensitive()
    {
        var pack = SamplePack();
        var restored = VoicePack.FromJson(pack.ToJson());
        var elena = restored.Entries.Single(e => e.Name == "ELENA");

        Assert.Equal("whisper-soft", elena.PresetFor("FEAR"));
        Assert.Equal("whisper-soft", elena.PresetFor("fear"));
        Assert.Null(elena.PresetFor("joy"));
    }

    [Fact]
    public void FromJson_rejects_empty_input()
    {
        var ex = Assert.Throws<VoicePackException>(() => VoicePack.FromJson(""));
        Assert.Contains("empty", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FromJson_rejects_malformed_json()
    {
        var ex = Assert.Throws<VoicePackException>(() => VoicePack.FromJson("{ not json"));
        Assert.Contains("malformed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FromJson_rejects_missing_pack_name()
    {
        var json = """{"version":1,"name":"","entries":[{"name":"A","voice":"V"}]}""";
        var ex = Assert.Throws<VoicePackException>(() => VoicePack.FromJson(json));
        Assert.Contains("name is required", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FromJson_rejects_empty_entries()
    {
        var json = """{"version":1,"name":"Cast","entries":[]}""";
        var ex = Assert.Throws<VoicePackException>(() => VoicePack.FromJson(json));
        Assert.Contains("at least one", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FromJson_rejects_entry_without_name()
    {
        var json = """{"version":1,"name":"Cast","entries":[{"voice":"V"}]}""";
        var ex = Assert.Throws<VoicePackException>(() => VoicePack.FromJson(json));
        Assert.Contains("missing a character name", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FromJson_rejects_duplicate_entry_names_case_insensitively()
    {
        var json = """
            {"version":1,"name":"Cast","entries":[
              {"name":"Elena","voice":"V"},
              {"name":"ELENA","voice":"W"}]}
            """;
        var ex = Assert.Throws<VoicePackException>(() => VoicePack.FromJson(json));
        Assert.Contains("Duplicate character name", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FromJson_rejects_alias_colliding_with_a_name()
    {
        var json = """
            {"version":1,"name":"Cast","entries":[
              {"name":"ELENA","voice":"V"},
              {"name":"MARCO","voice":"W","aliases":["elena"]}]}
            """;
        var ex = Assert.Throws<VoicePackException>(() => VoicePack.FromJson(json));
        Assert.Contains("collides", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FromJson_drops_blank_aliases()
    {
        // Empty/whitespace aliases are ignored for matching; only the canonical name
        // is required. A blank alias must not silently match anyone.
        var json = """{"version":1,"name":"Cast","entries":[{"name":"A","voice":"V","aliases":["  "]}]}""";
        var pack = VoicePack.FromJson(json);
        Assert.Null(pack.FindEntry("  "));
        Assert.NotNull(pack.FindEntry("A"));
    }

    [Fact]
    public void FromJson_rejects_version_zero()
    {
        var json = """{"version":0,"name":"Cast","entries":[{"name":"A","voice":"V"}]}""";
        var ex = Assert.Throws<VoicePackException>(() => VoicePack.FromJson(json));
        Assert.Contains("version", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FromJson_rejects_future_version()
    {
        var json = """{"version":99,"name":"Cast","entries":[{"name":"A","voice":"V"}]}""";
        var ex = Assert.Throws<VoicePackException>(() => VoicePack.FromJson(json));
        Assert.Contains("newer than this app supports", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FromJson_rejects_embedded_wav_bytes_key()
    {
        // The strict reader must refuse packs that smuggle binary audio into the JSON,
        // even though the model has no byte fields.
        var json = """
            {"version":1,"name":"Cast","entries":[
              {"name":"A","voice":"V","wavBytes":"UklGRg=="}]}
            """;
        Assert.Throws<VoicePackException>(() => VoicePack.FromJson(json));
    }

    [Fact]
    public void FindEntry_matches_name_case_insensitively()
    {
        var pack = SamplePack();

        Assert.NotNull(pack.FindEntry("elena"));
        Assert.Equal("ELENA", pack.FindEntry("ELENA")!.Name);
        Assert.Null(pack.FindEntry("STRANGER"));
        Assert.Null(pack.FindEntry(""));
    }

    [Fact]
    public void FindEntry_matches_through_aliases()
    {
        var pack = SamplePack();

        var viaAlias = pack.FindEntry("lena");
        Assert.NotNull(viaAlias);
        Assert.Equal("ELENA", viaAlias!.Name);
    }

    [Fact]
    public void Versioning_rules()
    {
        Assert.True(VoicePackVersioning.CanRead(1, VoicePack.CurrentVersion));
        Assert.True(VoicePackVersioning.CanRead(VoicePack.CurrentVersion, VoicePack.CurrentVersion));
        Assert.False(VoicePackVersioning.CanRead(VoicePack.CurrentVersion + 1, VoicePack.CurrentVersion));
        Assert.False(VoicePackVersioning.CanRead(0, VoicePack.CurrentVersion));

        Assert.True(VoicePackVersioning.IsAdditiveChange(fieldOptional: true, changesSemantics: false));
        Assert.False(VoicePackVersioning.IsAdditiveChange(fieldOptional: false, changesSemantics: false));
        Assert.False(VoicePackVersioning.IsAdditiveChange(fieldOptional: true, changesSemantics: true));

        Assert.Contains("No problems", VoicePackVersioning.FormatProblems([]));
        Assert.Contains("1. bad", VoicePackVersioning.FormatProblems(["bad"]));
    }
}