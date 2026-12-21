namespace AudioNovelify.Core;

public sealed class VoiceMap
{
    private readonly Dictionary<string, string> _aliasOf;

    public VoiceMap(IReadOnlyDictionary<string, string> aliasOf)
    {
        _aliasOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (aliasOf is null)
            return;
        foreach (var entry in aliasOf)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || string.IsNullOrWhiteSpace(entry.Value))
                continue;
            _aliasOf[entry.Key.Trim()] = entry.Value.Trim();
        }
    }

    public string ResolveTarget(string speaker)
    {
        var current = speaker ?? string.Empty;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current };
        while (_aliasOf.TryGetValue(current, out var next))
        {
            if (!seen.Add(next))
                return speaker ?? string.Empty;
            current = next;
        }
        return current;
    }
}