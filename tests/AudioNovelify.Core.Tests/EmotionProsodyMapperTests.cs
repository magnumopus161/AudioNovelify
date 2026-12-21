using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Core.Tests;

public sealed class EmotionProsodyMapperTests
{
    [Theory]
    [InlineData("neutral")]
    [InlineData("happy")]
    [InlineData("sad")]
    [InlineData("angry")]
    [InlineData("fear")]
    [InlineData("surprise")]
    [InlineData("disgust")]
    [InlineData("shame")]
    [InlineData("hope")]
    [InlineData("tense")]
    [InlineData("tender")]
    [InlineData("mocking")]
    public void All_twelve_emotions_map_without_throwing(string emotion)
    {
        var directive = EmotionProsodyMapper.Map(
            new ProsodyRequest(emotion, 0.5, "en"),
            RenderProviderKind.Generic);

        Assert.False(string.IsNullOrWhiteSpace(directive.Instruct));
        Assert.InRange(directive.Speed, 0.5, 2.0);
        Assert.Null(directive.Style);
        Assert.Null(directive.Exaggeration);
        Assert.Null(directive.Stability);
    }

    [Fact]
    public void All_twelve_emotions_have_elevenlabs_fields()
    {
        foreach (var emotion in Emotion.All)
        {
            var directive = EmotionProsodyMapper.Map(
                new ProsodyRequest(emotion, 1.0, "en"),
                RenderProviderKind.ElevenLabs);

            Assert.NotNull(directive.Style);
            Assert.NotNull(directive.Exaggeration);
            Assert.NotNull(directive.Stability);
            Assert.InRange(directive.Style!.Value, 0.0, 1.0);
            Assert.InRange(directive.Exaggeration!.Value, 0.0, 1.0);
            Assert.InRange(directive.Stability!.Value, 0.0, 1.0);
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.5)]
    [InlineData(1.0)]
    public void Intensity_scales_prosody_monotonically(double intensity)
    {
        var low = EmotionProsodyMapper.Map(
            new ProsodyRequest("angry", Math.Max(0, intensity - 0.4), "en"),
            RenderProviderKind.ElevenLabs);
        var high = EmotionProsodyMapper.Map(
            new ProsodyRequest("angry", intensity, "en"),
            RenderProviderKind.ElevenLabs);

        // Higher intensity => more exaggeration, more speed deviation, more instability.
        Assert.True(high.Exaggeration >= low.Exaggeration);
        Assert.True(Math.Abs(high.Speed - 1.0) >= Math.Abs(low.Speed - 1.0) - 1e-9);
        Assert.True(high.Stability <= low.Stability);
    }

    [Fact]
    public void Zero_intensity_is_neutral_emphasis()
    {
        var d = EmotionProsodyMapper.Map(
            new ProsodyRequest("angry", 0.0, "en"),
            RenderProviderKind.ElevenLabs);

        Assert.Equal(1.0, d.Speed);
        Assert.Equal(0.0, d.PitchOffset);
        Assert.Equal(0.0, d.Style);
        Assert.Equal(0.0, d.Exaggeration);
    }

    [Fact]
    public void Intensity_out_of_range_is_clamped()
    {
        var neg = EmotionProsodyMapper.Map(new ProsodyRequest("happy", -5, "en"), RenderProviderKind.ElevenLabs);
        var over = EmotionProsodyMapper.Map(new ProsodyRequest("happy", 5, "en"), RenderProviderKind.ElevenLabs);
        var at1 = EmotionProsodyMapper.Map(new ProsodyRequest("happy", 1, "en"), RenderProviderKind.ElevenLabs);

        // -5 clamps to 0, 5 clamps to 1.
        var at0 = EmotionProsodyMapper.Map(new ProsodyRequest("happy", 0, "en"), RenderProviderKind.ElevenLabs);
        Assert.Equal(at0, neg);
        Assert.Equal(at1, over);
    }

    [Fact]
    public void Unknown_emotion_falls_back_to_neutral_but_keeps_instruct()
    {
        var d = EmotionProsodyMapper.Map(
            new ProsodyRequest("sleepy", 1.0, "en"),
            RenderProviderKind.ElevenLabs);

        // Speed/pitch of neutral; instruct is the generated neutral line (no throw).
        Assert.Equal(1.0, d.Speed);
        Assert.Equal(0.0, d.PitchOffset);
        Assert.Contains("calm", d.Instruct, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Emotion_name_is_normalized_case_insensitively()
    {
        var upper = EmotionProsodyMapper.Map(new ProsodyRequest("ANGRY", 1.0), RenderProviderKind.ElevenLabs);
        var lower = EmotionProsodyMapper.Map(new ProsodyRequest("angry", 1.0), RenderProviderKind.ElevenLabs);

        Assert.Equal(lower, upper);
    }

    [Fact]
    public void Instruct_resolution_preset_wins_over_chunk_wins_over_default()
    {
        var presets = new[] { new EmotionProsodyPreset("angry", Instruct: "preset line") };

        var withPreset = EmotionProsodyMapper.Map(
            new ProsodyRequest("angry", 0.5, "en", DefaultInstruct: "chunk line"),
            RenderProviderKind.Generic,
            presets: presets);
        Assert.Equal("preset line", withPreset.Instruct);

        var chunkOnly = EmotionProsodyMapper.Map(
            new ProsodyRequest("angry", 0.5, "en", DefaultInstruct: "chunk line"),
            RenderProviderKind.Generic);
        Assert.Equal("chunk line", chunkOnly.Instruct);

        var generated = EmotionProsodyMapper.Map(
            new ProsodyRequest("angry", 0.5, "en"),
            RenderProviderKind.Generic);
        Assert.Contains("angry", generated.Instruct, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Preset_speed_and_pitch_override_mapped_values()
    {
        var presets = new[] { new EmotionProsodyPreset("angry", Speed: 1.5, PitchOffset: 3.0) };

        var d = EmotionProsodyMapper.Map(
            new ProsodyRequest("angry", 1.0, "en"),
            RenderProviderKind.ElevenLabs,
            presets: presets);

        Assert.Equal(1.5, d.Speed);
        Assert.Equal(3.0, d.PitchOffset);
        // Provider fields still come from emotion+intensity, not the preset.
        Assert.NotNull(d.Style);
    }

    [Fact]
    public void Preset_matching_is_case_insensitive()
    {
        var presets = new[] { new EmotionProsodyPreset("  ANGRY ", Instruct: "preset line") };

        var d = EmotionProsodyMapper.Map(
            new ProsodyRequest("Angry", 0.5, "en"),
            RenderProviderKind.Generic,
            presets: presets);

        Assert.Equal("preset line", d.Instruct);
    }

    [Fact]
    public void Simple_emotion_dictionary_form_is_supported()
    {
        var d = EmotionProsodyMapper.Map(
            new ProsodyRequest("fear", 0.5, "en"),
            RenderProviderKind.Generic,
            presetByEmotion: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["fear"] = "trembling whisper",
            });

        Assert.Equal("trembling whisper", d.Instruct);
    }

    [Fact]
    public void Non_english_language_appends_language_hint_for_generic()
    {
        var d = EmotionProsodyMapper.Map(
            new ProsodyRequest("happy", 0.5, "vi"),
            RenderProviderKind.Generic);

        Assert.Contains("vi", d.Instruct, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Do not translate", d.Instruct, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generic_provider_gets_no_elevenlabs_fields()
    {
        var d = EmotionProsodyMapper.Map(
            new ProsodyRequest("happy", 1.0, "en"),
            RenderProviderKind.Generic);

        Assert.Null(d.Style);
        Assert.Null(d.Exaggeration);
        Assert.Null(d.Stability);
    }

    [Fact]
    public void Seed_hint_is_deterministic_and_positive()
    {
        var a = EmotionProsodyMapper.ComputeSeedHint("hello world", "Alice", "happy", 0.7);
        var b = EmotionProsodyMapper.ComputeSeedHint("hello world", "Alice", "happy", 0.7);
        var c = EmotionProsodyMapper.ComputeSeedHint("hello world", "Bob", "happy", 0.7);

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.True(a > 0);
    }

    [Fact]
    public void Map_throws_on_null_request()
    {
        Assert.Throws<ArgumentNullException>(() =>
            EmotionProsodyMapper.Map(null!, RenderProviderKind.Generic));
    }
}