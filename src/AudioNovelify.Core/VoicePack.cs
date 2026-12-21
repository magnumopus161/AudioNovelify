using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioNovelify.Core;

/// <summary>
/// One character entry in a voice pack (cast-packs F1/F5, ROADMAP M3).
/// Carries voice assignment plus optional reference/cloning hints, per-emotion
/// preset ids, a visual description, and name aliases. Never carries WAV bytes:
/// reference audio is always a path hint resolved locally on the target machine.
/// </summary>
public sealed record VoicePackEntry
{
    /// <summary>Canonical character name. Required.</summary>
    public string Name { get; init; } = "";

    /// <summary>Voice id for TTS. Empty means "leave the project's current voice untouched" on apply.</summary>
    public string Voice { get; init; } = "";

    /// <summary>Hint path to a reference/cloning WAV on the target machine (never embedded bytes).</summary>
    public string ReferenceWavHint { get; init; } = "";

    /// <summary>Per-emotion preset ids feeding <c>EmotionProsodyMapper</c> presets (cast-packs F5).</summary>
    public Dictionary<string, string> EmotionProfilePresets { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Case-insensitive lookup over <see cref="EmotionProfilePresets"/> even when
    /// the dictionary was constructed with the default comparer (e.g. by the deserializer).</summary>
    public string? PresetFor(string emotion)
    {
        var key = (emotion ?? "").Trim();
        if (key.Length == 0)
            return null;
        if (EmotionProfilePresets.TryGetValue(key, out var exact))
            return exact;
        foreach (var (k, v) in EmotionProfilePresets)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                return v;
        }

        return null;
    }

    /// <summary>
    /// Visual (appearance) description. Nullable: null means the pack does not carry a
    /// visual description, so applying the pack must never touch an existing one.
    /// </summary>
    public string? VisualDescription { get; init; }

    /// <summary>Extra names this character answers to (matched case-insensitively on apply).</summary>
    public List<string> Aliases { get; init; } = new();
}

/// <summary>
/// A versioned, portable cast pack: character name to voice/mapping recipe.
/// Pure data with JSON serialization + validation; no dependencies, no WAV bytes.
/// </summary>
public sealed record VoicePack
{
    /// <summary>Current pack format version. Bump only with a documented rule change.</summary>
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;

    /// <summary>Pack display name. Required.</summary>
    public string Name { get; init; } = "";

    public List<VoicePackEntry> Entries { get; init; } = new();

    private static readonly JsonSerializerOptions WriterOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Strict reader: unknown properties (e.g. smuggled "wavBytes") are rejected so packs
    /// can never carry embedded audio, and malformed shapes fail loudly.
    /// </summary>
    private static readonly JsonSerializerOptions ReaderOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public string ToJson() => JsonSerializer.Serialize(this, WriterOptions);

    /// <summary>
    /// Parses and validates pack JSON. Throws <see cref="VoicePackException"/> with the
    /// first validation problem found (never a raw deserializer exception for known bad shapes).
    /// </summary>
    public static VoicePack FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new VoicePackException("Pack JSON is empty.");

        VoicePack? pack;
        try
        {
            pack = JsonSerializer.Deserialize<VoicePack>(json, ReaderOptions);
        }
        catch (JsonException ex)
        {
            throw new VoicePackException($"Pack JSON is malformed: {ex.Message}", ex);
        }

        if (pack is null)
            throw new VoicePackException("Pack JSON is empty.");

        pack.Validate();
        return pack;
    }

    /// <summary>
    /// Validates the pack in place. Throws <see cref="VoicePackException"/> listing the first
    /// problem found. Rules: version in range, name required, at least one entry, entry names
    /// required and unique (case-insensitive), alias names required, no duplicate names/aliases
    /// across entries, and no embedded wav bytes (the model has no byte fields; a "wav" key in
    /// the raw JSON is rejected by the strict reader in <see cref="FromJson"/>).
    /// </summary>
    public VoicePack Validate()
    {
        if (Version < 1)
            throw new VoicePackException("Pack version must be >= 1.");

        if (Version > CurrentVersion)
            throw new VoicePackException(
                $"Pack version {Version} is newer than this app supports (max {CurrentVersion}); upgrade AudioNovelify.");

        if (string.IsNullOrWhiteSpace(Name))
            throw new VoicePackException("Pack name is required.");

        if (Entries.Count == 0)
            throw new VoicePackException("Pack must contain at least one character entry.");

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entryIndex = 0;
        foreach (var entry in Entries)
        {
            entryIndex++;
            // Matching is always on trimmed values (see NormalizedName/NormalizedAliases),
            // so hand-built packs behave like deserialized ones.
            var name = NormalizedName(entry);
            if (name.Length == 0)
                throw new VoicePackException($"Entry #{entryIndex} is missing a character name.");
            if (!seenNames.Add(name))
                throw new VoicePackException($"Duplicate character name '{name}' in pack.");

            foreach (var trimmedAlias in NormalizedAliases(entry))
            {
                if (!seenNames.Add(trimmedAlias))
                    throw new VoicePackException($"Alias '{trimmedAlias}' (entry '{name}') collides with a pack name or another alias.");
                if (!seenAliases.Add(trimmedAlias))
                    throw new VoicePackException($"Duplicate alias '{trimmedAlias}' in pack.");
            }
        }

        return this;
    }

    private static string NormalizedName(VoicePackEntry entry) => (entry.Name ?? "").Trim();

    private static IEnumerable<string> NormalizedAliases(VoicePackEntry entry) =>
        (entry.Aliases ?? []).Select(a => (a ?? "").Trim()).Where(a => a.Length > 0);

    /// <summary>
    /// Resolves a character name (or alias) to its entry, case-insensitively.
    /// Alias hits return the owning entry.
    /// </summary>
    public VoicePackEntry? FindEntry(string name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0)
            return null;

        foreach (var entry in Entries)
        {
            if (string.Equals((entry.Name ?? "").Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                return entry;
        }

        foreach (var entry in Entries)
        {
            foreach (var alias in NormalizedAliases(entry))
            {
                if (string.Equals(alias, trimmed, StringComparison.OrdinalIgnoreCase))
                    return entry;
            }
        }

        return null;
    }
}

/// <summary>Thrown for any invalid pack content (parse or validation failure).</summary>
public sealed class VoicePackException : Exception
{
    public VoicePackException(string message) : base(message) { }

    public VoicePackException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Pack version bump rules (cast-packs F1). Pure policy, unit-tested:
/// <list type="bullet">
/// <item>Same version: only additive, optional-field changes are allowed (older readers ignore them).</item>
/// <item>Changing or removing a field's meaning, tightening validation, or changing match semantics REQUIRES a version bump.</item>
/// <item>Packs with a higher version than the app supports must be rejected, never partially applied.</item>
/// </list>
/// </summary>
public static class VoicePackVersioning
{
    /// <summary>
    /// Returns the minimum reader version needed to safely read a pack written at
    /// <paramref name="packVersion"/>, given the reader supports up to
    /// <paramref name="readerVersion"/>. Equal versions always read; older versions read as-is
    /// (forward compatible: missing optional fields take defaults); newer versions are rejected.
    /// </summary>
    public static bool CanRead(int packVersion, int readerVersion) =>
        packVersion >= 1 && packVersion <= readerVersion;

    /// <summary>
    /// Whether a change to a pack's shape is safe to keep on the same version.
    /// Additive optional fields only; anything semantic needs <see cref="VoicePack.CurrentVersion"/> bump.
    /// </summary>
    public static bool IsAdditiveChange(bool fieldOptional, bool changesSemantics) =>
        fieldOptional && !changesSemantics;

    /// <summary>Formats a validation failure list as a human-readable message (first line = summary).</summary>
    public static string FormatProblems(IEnumerable<string> problems)
    {
        var list = problems.ToList();
        return list.Count == 0
            ? "No problems found."
            : string.Join(Environment.NewLine, list.Select((p, i) => $"{i + 1}. {p}"));
    }
}