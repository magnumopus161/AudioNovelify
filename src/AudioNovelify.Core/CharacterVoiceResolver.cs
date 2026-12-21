namespace AudioNovelify.Core;

public sealed record CharacterVoiceProfile(
    string Name,
    string Voice,
    string AliasOf = "",
    string ReferenceWavPath = "");

public sealed record ResolvedVoice(
    string EffectiveSpeaker,
    string Voice,
    string ReferenceWavPath);

/// <summary>
/// Instance resolver built once from the character profiles; Resolve is O(chain length).
/// </summary>
public sealed class CharacterVoiceResolverInstance
{
    private readonly Dictionary<string, CharacterVoiceProfile> _byName;
    private readonly VoiceMap _voiceMap;
    private readonly string _fallbackVoice;

    public CharacterVoiceResolverInstance(
        IEnumerable<CharacterVoiceProfile> characters,
        string fallbackVoice)
    {
        _fallbackVoice = fallbackVoice ?? string.Empty;
        _byName = new Dictionary<string, CharacterVoiceProfile>(StringComparer.OrdinalIgnoreCase);
        ArgumentNullException.ThrowIfNull(characters);
        foreach (var ch in characters)
        {
            var name = (ch.Name ?? string.Empty).Trim();
            if (name.Length == 0)
                continue;
            _byName[name] = ch with
            {
                Name = name,
                Voice = (ch.Voice ?? string.Empty).Trim(),
                AliasOf = (ch.AliasOf ?? string.Empty).Trim(),
                ReferenceWavPath = (ch.ReferenceWavPath ?? string.Empty).Trim(),
            };
        }

        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in _byName.Values)
        {
            if (string.IsNullOrWhiteSpace(ch.AliasOf))
                continue;
            var target = _byName.TryGetValue(ch.AliasOf, out var targetProfile)
                ? targetProfile.Name
                : ch.AliasOf;
            aliases[ch.Name] = target;
        }
        _voiceMap = new VoiceMap(aliases);
    }

    public ResolvedVoice Resolve(string speaker)
    {
        var trimmedSpeaker = (speaker ?? string.Empty).Trim();
        var startKey = _byName.TryGetValue(trimmedSpeaker, out var initialProfile)
            ? initialProfile.Name
            : trimmedSpeaker;
        var effectiveSpeaker = _voiceMap.ResolveTarget(startKey);

        if (_byName.TryGetValue(effectiveSpeaker, out var resolved))
        {
            return new ResolvedVoice(
                resolved.Name,
                NonEmptyOrFallback(resolved.Voice, _fallbackVoice),
                resolved.ReferenceWavPath);
        }

        if (_byName.TryGetValue(trimmedSpeaker, out var original))
        {
            return new ResolvedVoice(
                original.Name,
                NonEmptyOrFallback(original.Voice, _fallbackVoice),
                original.ReferenceWavPath);
        }

        return new ResolvedVoice(effectiveSpeaker, _fallbackVoice, string.Empty);
    }

    private static string NonEmptyOrFallback(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}

public static class CharacterVoiceResolver
{
    /// <summary>
    /// Static convenience that rebuilds the profile lookup per call.
    /// For hot paths construct a CharacterVoiceResolverInstance once and call Resolve repeatedly.
    /// </summary>
    public static ResolvedVoice Resolve(
        string speaker,
        IEnumerable<CharacterVoiceProfile> characters,
        string fallbackVoice) =>
        new CharacterVoiceResolverInstance(characters, fallbackVoice).Resolve(speaker);
}