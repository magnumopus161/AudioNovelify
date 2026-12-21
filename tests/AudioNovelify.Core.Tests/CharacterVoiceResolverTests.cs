using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Core.Tests;

public sealed class CharacterVoiceResolverTests
{
    [Fact]
    public void Resolve_returns_direct_character_voice_and_reference_wav()
    {
        var chars = new[]
        {
            new CharacterVoiceProfile("ELENA", "Bella", "", @"C:\voices\elena.wav"),
            new CharacterVoiceProfile("NARRATOR", "Ryan", "", ""),
        };

        var resolved = CharacterVoiceResolver.Resolve("elena", chars, "DefaultVoice");

        Assert.Equal("ELENA", resolved.EffectiveSpeaker);
        Assert.Equal("Bella", resolved.Voice);
        Assert.Equal(@"C:\voices\elena.wav", resolved.ReferenceWavPath);
    }

    [Fact]
    public void Resolve_follows_transitive_alias_chain_to_target_voice_and_wav()
    {
        var chars = new[]
        {
            new CharacterVoiceProfile("YOUNG ELENA", "TempVoice", "ELENA", ""),
            new CharacterVoiceProfile("ELENA", "WhisperVoice", "ELENA_PRIME", ""),
            new CharacterVoiceProfile("ELENA_PRIME", "Serene", "", @"C:\voices\elena_prime.wav"),
        };

        var resolved = CharacterVoiceResolver.Resolve("YOUNG ELENA", chars, "Fallback");

        Assert.Equal("ELENA_PRIME", resolved.EffectiveSpeaker);
        Assert.Equal("Serene", resolved.Voice);
        Assert.Equal(@"C:\voices\elena_prime.wav", resolved.ReferenceWavPath);
    }

    [Fact]
    public void Resolve_handles_cycles_and_falls_back_to_default_voice()
    {
        var chars = new[]
        {
            new CharacterVoiceProfile("A", "", "B", ""),
            new CharacterVoiceProfile("B", "VoiceB", "A", ""),
        };

        var cycleResolved = CharacterVoiceResolver.Resolve("A", chars, "ProjectDefault");
        Assert.Equal("A", cycleResolved.EffectiveSpeaker);
        Assert.Equal("ProjectDefault", cycleResolved.Voice);
        Assert.Equal("", cycleResolved.ReferenceWavPath);

        var unknownResolved = CharacterVoiceResolver.Resolve("STRANGER", chars, "ProjectDefault");
        Assert.Equal("STRANGER", unknownResolved.EffectiveSpeaker);
        Assert.Equal("ProjectDefault", unknownResolved.Voice);
        Assert.Equal("", unknownResolved.ReferenceWavPath);
    }

    [Fact]
    public void Instance_resolver_matches_static_result() {
        var chars = new[]
        {
            new CharacterVoiceProfile("YOUNG ELENA", "TempVoice", "ELENA", ""),
            new CharacterVoiceProfile("ELENA", "Serene", "", @"C:\voices\elena.wav"),
        };

        var instance = new CharacterVoiceResolverInstance(chars, "Fallback");
        var viaInstance = instance.Resolve(" young elena ");
        var viaStatic = CharacterVoiceResolver.Resolve("young ELENA", chars, "Fallback");

        Assert.Equal(viaStatic, viaInstance);
        Assert.Equal("ELENA", viaInstance.EffectiveSpeaker);
        Assert.Equal("Serene", viaInstance.Voice);

        // Second and later calls reuse the built lookup with no profile re-scan.
        Assert.Equal(viaInstance.Voice, instance.Resolve("ELENA").Voice);
    }
}
