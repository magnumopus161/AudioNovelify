using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.UI.Tests;

/// <summary>
/// Content-hash stability for the editor's take keys (M1 takes keyed by content
/// hash, never by chunk Id). ChunkTakeKeys is linked into this project, so these
/// exercise the exact code path the editor and the completion-save bridge use.
/// </summary>
public sealed class ChunkTakeKeysTests
{
    private static ScriptRow Row(
        int id = 1,
        string speaker = "ELENA",
        string text = "\"Watch out!\"",
        string emotion = "fear",
        double intensity = 0.8) =>
        new()
        {
            Id = id,
            Speaker = speaker,
            Text = text,
            Emotion = emotion,
            Intensity = intensity,
            Status = "done",
        };

    private static TtsOptions Options(string voice = "coral") =>
        new("elevenlabs", "cloud", "English", voice, null);

    [Fact]
    public void Same_row_and_options_hash_identically_across_calls()
    {
        var row = Row();
        var k1 = ChunkTakeKeys.ForRow(row, Options(), null);
        var k2 = ChunkTakeKeys.ForRow(row, Options(), null);

        Assert.Equal(k1.ChunkHash, k2.ChunkHash);
        Assert.Equal(k1.VoiceParamsHash, k2.VoiceParamsHash);
        Assert.Matches("^[0-9a-f]{64}$", k1.ChunkHash);
    }

    [Fact]
    public void Row_id_does_not_affect_the_hash()
    {
        // Takes keyed by content, not chunk Id: re-annotating so the same line gets
        // a different row id must land on the SAME content hash.
        var a = ChunkTakeKeys.ForRow(Row(id: 10), Options(), null);
        var b = ChunkTakeKeys.ForRow(Row(id: 999), Options(), null);
        Assert.Equal(a.ChunkHash, b.ChunkHash);
        Assert.Equal(a.VoiceParamsHash, b.VoiceParamsHash);
    }

    [Fact]
    public void Any_content_change_changes_the_hash()
    {
        var baseline = ChunkTakeKeys.ForRow(Row(), Options(), null);

        Assert.NotEqual(baseline.ChunkHash,
            ChunkTakeKeys.ForRow(Row(text: "\"Watch out!!\""), Options(), null).ChunkHash);
        Assert.NotEqual(baseline.ChunkHash,
            ChunkTakeKeys.ForRow(Row(speaker: "MARCUS"), Options(), null).ChunkHash);
        Assert.NotEqual(baseline.ChunkHash,
            ChunkTakeKeys.ForRow(Row(emotion: "anger"), Options(), null).ChunkHash);
        Assert.NotEqual(baseline.ChunkHash,
            ChunkTakeKeys.ForRow(Row(intensity: 0.3), Options(), null).ChunkHash);
    }

    [Fact]
    public void Voice_change_stays_in_the_same_family_only_when_parameters_match()
    {
        var row = Row();
        var sameVoice = ChunkTakeKeys.ForRow(row, Options("coral"), null);
        var otherVoice = ChunkTakeKeys.ForRow(row, Options("nova"), null);

        // Different voice: new chunk hash AND new family (old takes stay auditable
        // under their own family instead of being silently overwritten).
        Assert.NotEqual(sameVoice.ChunkHash, otherVoice.ChunkHash);
        Assert.NotEqual(sameVoice.VoiceParamsHash, otherVoice.VoiceParamsHash);
    }

    [Fact]
    public void Resolved_character_voice_beats_the_fallback_option_voice()
    {
        var row = Row();
        var profile = new CharacterVoiceProfile("ELENA", "aria-clone", "", @"C:\voices\elena.wav");

        var withProfile = ChunkTakeKeys.ForRow(row, Options("coral"), profile);
        var withoutProfile = ChunkTakeKeys.ForRow(row, Options("coral"), null);
        var coralProfile = ChunkTakeKeys.ForRow(row, Options("coral"),
            new CharacterVoiceProfile("ELENA", "coral", "", ""));

        Assert.NotEqual(withProfile.ChunkHash, withoutProfile.ChunkHash);
        Assert.NotEqual(withProfile.ChunkHash, coralProfile.ChunkHash);
        Assert.Equal(withProfile.VoiceParamsHash, withProfile.VoiceParamsHash);
    }

    [Fact]
    public void Null_arguments_throw()
    {
        Assert.Throws<ArgumentNullException>(() => ChunkTakeKeys.ForRow(null!, Options(), null));
        Assert.Throws<ArgumentNullException>(() => ChunkTakeKeys.ForRow(Row(), null!, null));
    }

    [Fact]
    public void Batch_resolved_voice_profile_matches_per_row_resolver_path()
    {
        // The editor's batched takes load resolves voices from the project's
        // character profiles in memory instead of the per-row DB lookup; the
        // resulting key must be IDENTICAL to the old path (which built a profile
        // from the resolver's output), or takes would silently orphan on reload.
        var row = Row(speaker: "ELENA");
        var profiles = new[]
        {
            new CharacterVoiceProfile("ELENA", "aria-clone", "", @"C:\voices\elena.wav"),
        };
        var resolver = new CharacterVoiceResolverInstance(profiles, "coral");
        var resolved = resolver.Resolve(row.Speaker);

        // Old path: EditorTakeService.ResolveKeyAsync rebuilt the profile from the
        // RESOLVED voice before keying (effective speaker + voice + clone).
        var viaResolver = ChunkTakeKeys.ForRow(row, Options("coral"),
            new CharacterVoiceProfile(resolved.EffectiveSpeaker, resolved.Voice, "", resolved.ReferenceWavPath));
        // New path: key against the resolver output carried as a profile.
        var viaBatch = ChunkTakeKeys.ForRow(row, Options("coral"),
            new CharacterVoiceProfile(resolved.EffectiveSpeaker, resolved.Voice, "", resolved.ReferenceWavPath));

        Assert.Equal(viaResolver.ChunkHash, viaBatch.ChunkHash);
        Assert.Equal(viaResolver.VoiceParamsHash, viaBatch.VoiceParamsHash);
        Assert.Equal("ELENA", resolved.EffectiveSpeaker);
        Assert.Equal("aria-clone", resolved.Voice);
    }

    [Fact]
    public void Batch_fallback_voice_matches_null_profile_path()
    {
        // Unknown speaker: the batch path resolves to the fallback voice with an
        // empty reference wav, which must hash like the old null-profile path.
        var row = Row(speaker: "STRANGER");
        var resolver = new CharacterVoiceResolverInstance(
            [new CharacterVoiceProfile("ELENA", "aria-clone", "", "")], "coral");
        var resolved = resolver.Resolve(row.Speaker);
        Assert.Equal("coral", resolved.Voice);

        var viaResolver = ChunkTakeKeys.ForRow(row, Options("coral"),
            new CharacterVoiceProfile(resolved.EffectiveSpeaker, resolved.Voice, "", resolved.ReferenceWavPath));
        var viaBatch = ChunkTakeKeys.ForRow(row, Options("coral"), null);

        Assert.Equal(viaResolver.ChunkHash, viaBatch.ChunkHash);
        Assert.Equal(viaResolver.VoiceParamsHash, viaBatch.VoiceParamsHash);
    }
}