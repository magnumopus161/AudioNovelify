namespace AudioNovelify.Core;

public sealed class VoiceMap
{
    private readonly IReadOnlyDictionary<string, string> _aliasOf;

    public VoiceMap(IReadOnlyDictionary<string, string> aliasOf) => _aliasOf = aliasOf;

    public string ResolveTarget(string speaker)
    {
        var seen = new HashSet<string> { speaker };
        var current = speaker;
        while (_aliasOf.TryGetValue(current, out var next))
        {
            if (!seen.Add(next))
                return speaker;
            current = next;
        }
        return current;
    }
}
