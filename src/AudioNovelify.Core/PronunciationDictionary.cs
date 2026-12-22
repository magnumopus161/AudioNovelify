using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioNovelify.Core;

/// <summary>
/// One pronunciation entry: the surface form as it appears in script text and the
/// phonetic (or provider-markup-wrapped) text the TTS engine should read instead.
/// </summary>
/// <param name="Surface">The name/word as written in the script.</param>
/// <param name="Phonetic">The replacement text handed to the TTS engine.</param>
/// <param name="Language">BCP-47-ish language tag; empty means language-agnostic.</param>
/// <param name="Priority">
/// Tie-breaker for equal-length surface matches: higher wins, default 0.
/// </param>
public sealed record PronunciationEntry(
    string Surface,
    string Phonetic,
    string Language = "",
    int Priority = 0);

/// <summary>
/// Serializable form of a <see cref="PronunciationDictionary"/>. Kept separate so the
/// on-disk JSON stays a stable contract ({ "entries": [ ... ] }) regardless of how the
/// lookup structures evolve.
/// </summary>
public sealed record PronunciationDictionaryFile(
    [property: JsonPropertyName("entries")] List<PronunciationEntry> Entries);

/// <summary>
/// Pure pronunciation dictionary (M3 follow-up to mispronounced names): fixed surface ->
/// phonetic replacements with per-language awareness, longest-match lookup, and
/// validation. Immutable once constructed; use <see cref="Merge"/> for inheritance
/// (project overrides win over series entries) and <see cref="FromFile"/>/<see cref="Save"/>
/// for persistence.
/// </summary>
public sealed class PronunciationDictionary
{
    // Lookup key: language tag + case-folded trimmed surface. The same surface may
    // legitimately exist under different languages with different phonetics.
    private readonly Dictionary<string, List<PronunciationEntry>> _byKey;

    // Longest-match index: normalized surface (case-folded) -> distinct surface lengths,
    // longest first. Word-boundary scan uses this to avoid replacing "Ann" inside
    // "Anna" when "Anna" also has an entry.
    private readonly Dictionary<string, int[]> _lengthsBySurface;

    public PronunciationDictionary(IEnumerable<PronunciationEntry>? entries = null)
    {
        _byKey = new Dictionary<string, List<PronunciationEntry>>(StringComparer.Ordinal);
        _lengthsBySurface = new Dictionary<string, int[]>(StringComparer.Ordinal);

        foreach (var entry in entries ?? [])
        {
            Add(entry);
        }
    }

    /// <summary>Number of valid entries in the dictionary.</summary>
    public int Count
    {
        get
        {
            var total = 0;
            foreach (var list in _byKey.Values)
                total += list.Count;
            return total;
        }
    }

    /// <summary>True when the dictionary has no entries (zero-cost path for callers).</summary>
    public bool IsEmpty => Count == 0;

    /// <summary>
    /// All entries, ordered by surface then language then priority. Deterministic so
    /// serialization round-trips and UI listings are stable.
    /// </summary>
    public IReadOnlyList<PronunciationEntry> Entries
    {
        get
        {
            var all = _byKey.Values.SelectMany(list => list).ToList();
            all.Sort((a, b) =>
            {
                var bySurface = string.Compare(a.Surface, b.Surface, StringComparison.OrdinalIgnoreCase);
                if (bySurface != 0)
                    return bySurface;
                var byLang = string.Compare(a.Language, b.Language, StringComparison.OrdinalIgnoreCase);
                if (byLang != 0)
                    return byLang;
                return b.Priority.CompareTo(a.Priority);
            });
            return all;
        }
    }

    /// <summary>
    /// Adds one entry, throwing on invalid input:
    /// empty/whitespace surface or phonetic, and duplicate surface+language
    /// (uniqueness per language). Priority never disambiguates duplicates because
    /// lookup should never have to guess.
    /// </summary>
    public PronunciationDictionary Add(PronunciationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var surface = (entry.Surface ?? "").Trim();
        var phonetic = (entry.Phonetic ?? "").Trim();
        var lang = NormalizeLang(entry.Language);

        if (surface.Length == 0)
            throw new ArgumentException("Pronunciation entry surface must not be empty.", nameof(entry));
        if (phonetic.Length == 0)
            throw new ArgumentException(
                $"Pronunciation entry '{surface}' has an empty phonetic replacement.", nameof(entry));

        var key = MakeKey(lang, surface);
        if (!_byKey.TryGetValue(key, out var list))
        {
            list = [];
            _byKey[key] = list;
        }
        else if (list.Any(e => e.Surface.Equals(surface, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Duplicate pronunciation surface '{surface}' for language '{(lang.Length == 0 ? "*" : lang)}'.");
        }

        list.Add(entry with { Surface = surface, Phonetic = phonetic, Language = lang });
        IndexSurface(surface);
        return this;
    }

    /// <summary>
    /// Best match for an exact surface string: case-insensitive, language-aware.
    /// When the requested <paramref name="language"/> is supplied, entries tagged
    /// for that language win; otherwise a language-agnostic entry (or any-language
    /// entry when the tag matches nothing specific) is returned. Null when no entry
    /// matches.
    /// </summary>
    public PronunciationEntry? Lookup(string surface, string? language = null)
    {
        var trimmed = (surface ?? "").Trim();
        if (trimmed.Length == 0)
            return null;

        var lang = NormalizeLang(language);
        List<PronunciationEntry>? candidates = null;

        if (lang.Length > 0)
        {
            if (_byKey.TryGetValue(MakeKey(lang, trimmed), out var exact))
                candidates = exact;
        }

        // Language-agnostic pool, used both when the exact (lang, surface) key misses
        // and when the caller passed no language at all.
        if (candidates is null)
        {
            foreach (var (key, list) in _byKey)
            {
                var sep = key.IndexOf('\u001f'); // key = lang \u001f surface
                if (sep != 0) // a specific-language pool only matches an exact-language request above
                    continue;
                if (list.Any(e => e.Surface.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                {
                    candidates = list;
                    break;
                }
            }
        }

        if (candidates is null)
            return null;

        return candidates
            .Where(e => e.Surface.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.Priority)
            .First();
    }

    /// <summary>
    /// Merges override entries over base entries: entries from <paramref name="overrides"/>
    /// replace base entries with the same (language, surface) key; everything else is
    /// kept. This is the series -> project inheritance rule: the series dictionary is the
    /// base, the project dictionary overrides win.
    /// </summary>
    public static PronunciationDictionary Merge(
        PronunciationDictionary? baseDict,
        PronunciationDictionary? overrides)
    {
        var result = new PronunciationDictionary();
        foreach (var entry in (baseDict?.Entries ?? []))
            result.TryAdd(entry);
        foreach (var entry in (overrides?.Entries ?? []))
            result.Replace(entry);
        return result;
    }

    /// <summary>
    /// Applies <paramref name="entry"/>, replacing any existing entry with the same
    /// (language, surface) key. Used by <see cref="Merge"/> so overrides never hit the
    /// duplicate-surface validation error.
    /// </summary>
    internal PronunciationDictionary Replace(PronunciationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var surface = (entry.Surface ?? "").Trim();
        var lang = NormalizeLang(entry.Language);
        if (surface.Length == 0 || (entry.Phonetic ?? "").Trim().Length == 0)
            throw new ArgumentException("Invalid pronunciation entry for replace.", nameof(entry));

        // Drop existing entries for the same key, then add fresh.
        var key = MakeKey(lang, surface);
        if (_byKey.TryGetValue(key, out var list))
            list.RemoveAll(e => e.Surface.Equals(surface, StringComparison.OrdinalIgnoreCase));
        Add(entry);
        return this;
    }

    private PronunciationDictionary TryAdd(PronunciationEntry entry)
    {
        var surface = (entry.Surface ?? "").Trim();
        var lang = NormalizeLang(entry.Language);
        var key = MakeKey(lang, surface);
        var duplicate = _byKey.TryGetValue(key, out var list) &&
                        list.Any(e => e.Surface.Equals(surface, StringComparison.OrdinalIgnoreCase));
        if (!duplicate)
            Add(entry);
        return this;
    }

    private static string NormalizeLang(string? language) => (language ?? "").Trim();

    private static string MakeKey(string lang, string surface) =>
        lang + "\u001f" + surface.ToLowerInvariant();

    private void IndexSurface(string surface)
    {
        var norm = surface.ToLowerInvariant();
        if (!_lengthsBySurface.TryGetValue(norm, out var lengths) || !lengths.Contains(surface.Length))
        {
            var updated = ((lengths ?? []).Append(surface.Length))
                .Distinct()
                .OrderByDescending(n => n)
                .ToArray();
            _lengthsBySurface[norm] = updated;
        }
    }

    // ---- Persistence ----

    /// <summary>
    /// Loads a dictionary from JSON ({ "entries": [ ... ] }). Missing file is treated as
    /// an empty dictionary; malformed JSON or invalid entries throw so a corrupt file is
    /// never silently discarded.
    /// </summary>
    public static PronunciationDictionary FromFile(string path)
    {
        if (!File.Exists(path))
            return new PronunciationDictionary();

        var json = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(json))
            return new PronunciationDictionary();

        var file = JsonSerializer.Deserialize<PronunciationDictionaryFile>(json)
            ?? throw new InvalidOperationException($"Corrupt pronunciation dictionary file '{path}'.");

        return new PronunciationDictionary(file.Entries);
    }

    /// <summary>Loads a dictionary from a JSON string (throws on invalid input).</summary>
    public static PronunciationDictionary FromJson(string json)
    {
        var file = JsonSerializer.Deserialize<PronunciationDictionaryFile>(json)
            ?? throw new InvalidOperationException("Corrupt pronunciation dictionary JSON.");
        return new PronunciationDictionary(file.Entries);
    }

    /// <summary>Serializes the dictionary to indented JSON ({ "entries": [ ... ] }).</summary>
    public string ToJson() =>
        JsonSerializer.Serialize(
            new PronunciationDictionaryFile(Entries.ToList()),
            new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Writes the dictionary as indented JSON to <paramref name="path"/>.</summary>
    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, ToJson());
    }
}