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

public static class CharacterVoiceResolver
{
    public static ResolvedVoice Resolve(
        string speaker,
        IEnumerable<CharacterVoiceProfile> characters,
        string fallbackVoice)
    {
        var trimmedSpeaker = (speaker ?? string.Empty).Trim();
        var byName = new Dictionary<string, CharacterVoiceProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in characters)
        {
            var name = (ch.Name ?? string.Empty).Trim();
            if (name.Length == 0)
                continue;
            byName[name] = ch with
            {
                Name = name,
                Voice = (ch.Voice ?? string.Empty).Trim(),
                AliasOf = (ch.AliasOf ?? string.Empty).Trim(),
                ReferenceWavPath = (ch.ReferenceWavPath ?? string.Empty).Trim(),
            };
        }

        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in byName.Values)
        {
            if (string.IsNullOrWhiteSpace(ch.AliasOf))
                continue;
            var target = byName.TryGetValue(ch.AliasOf, out var targetProfile)
                ? targetProfile.Name
                : ch.AliasOf;
            aliases[ch.Name] = target;
        }

        var startKey = byName.TryGetValue(trimmedSpeaker, out var initialProfile)
            ? initialProfile.Name
            : trimmedSpeaker;
        var effectiveSpeaker = new VoiceMap(aliases).ResolveTarget(startKey);

        if (byName.TryGetValue(effectiveSpeaker, out var resolved))
        {
            return new ResolvedVoice(
                resolved.Name,
                NonEmptyOrFallback(resolved.Voice, fallbackVoice),
                resolved.ReferenceWavPath);
        }

        if (byName.TryGetValue(trimmedSpeaker, out var original))
        {
            return new ResolvedVoice(
                original.Name,
                NonEmptyOrFallback(original.Voice, fallbackVoice),
                original.ReferenceWavPath);
        }

        return new ResolvedVoice(effectiveSpeaker, fallbackVoice, string.Empty);
    }

    private static string NonEmptyOrFallback(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
