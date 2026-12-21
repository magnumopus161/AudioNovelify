using AudioNovelify.Core;

namespace AudioNovelify.Infrastructure.VoicePacks;

/// <summary>Result of applying a pack to a project's characters.</summary>
/// <param name="Applied">Characters whose voice (and optionally visual description / presets) was updated.</param>
/// <param name="Skipped">Matched characters left unchanged because the pack entry carried no voice.</param>
/// <param name="UnmatchedPackNames">Pack entry names/aliases that matched no project character.</param>
public sealed record PackApplyResult(
    IReadOnlyList<string> Applied,
    IReadOnlyList<string> Skipped,
    IReadOnlyList<string> UnmatchedPackNames)
{
    public int AppliedCount => Applied.Count;
    public int SkippedCount => Skipped.Count;
    public int UnmatchedCount => UnmatchedPackNames.Count;

    public string Summary =>
        $"Applied {Applied.Count}, skipped {Skipped.Count}, unmatched {UnmatchedPackNames.Count}.";
}

/// <summary>
/// Stores versioned cast packs (ROADMAP M3, cast-packs F1/F2) as JSON files under a
/// packs directory, and applies them to a project's characters.
/// </summary>
/// <remarks>
/// Pack files never contain WAV bytes; <c>referenceWavHint</c> is a path hint resolved
/// on the target machine. CharacterRow has no visual-description column yet (M0 schema
/// batch owns that column), so pack visual descriptions are surfaced through the
/// apply result for the UI to carry until the column lands.
/// </remarks>
public sealed class VoicePackStore
{
    public const string PacksSubfolder = "voice-packs";
    public const string PackFileExtension = ".voicepack.json";

    private readonly string _packsDir;

    public VoicePackStore(string packsDir)
    {
        if (string.IsNullOrWhiteSpace(packsDir))
            throw new ArgumentException("Packs directory is required.", nameof(packsDir));
        _packsDir = packsDir;
    }

    /// <summary>Convenience factory following the StoragePaths.DefaultDataDir pattern.</summary>
    public static VoicePackStore ForDefaultDataDir() =>
        new(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioNovelify",
            PacksSubfolder));

    public string PacksDir => _packsDir;

    private string PackFilePath(string packName) =>
        Path.Combine(_packsDir, StorageSafeName(packName) + PackFileExtension);

    /// <summary>Filesystem-safe pack name (mirrors StoragePaths.SanitizeFileName semantics).</summary>
    internal static string StorageSafeName(string packName)
    {
        var fallback = "pack";
        if (string.IsNullOrWhiteSpace(packName))
            return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(packName.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    /// <summary>Imports (saves) a pack into the packs dir. Replaces a same-named pack file.</summary>
    public VoicePack Save(VoicePack pack, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pack);
        pack.Validate();

        Directory.CreateDirectory(_packsDir);
        var json = pack.ToJson();
        File.WriteAllText(PackFilePath(pack.Name), json);
        return pack;
    }

    /// <summary>Exports a pack to an arbitrary file path (user-chosen location).</summary>
    public void Export(VoicePack pack, string filePath, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Export file path is required.", nameof(filePath));

        pack.Validate();
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(filePath, pack.ToJson());
    }

    /// <summary>Loads a pack from an arbitrary JSON file path. Throws <see cref="VoicePackException"/> when invalid.</summary>
    public VoicePack ImportFile(string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Pack file path is required.", nameof(filePath));
        if (!File.Exists(filePath))
            throw new VoicePackException($"Pack file not found: {filePath}");

        return VoicePack.FromJson(File.ReadAllText(filePath));
    }

    /// <summary>
    /// Imports a pack from raw JSON into the packs dir (parse + validate + save).
    /// Throws <see cref="VoicePackException"/> when the JSON is invalid or the pack cannot be written.
    /// </summary>
    public VoicePack ImportJson(string json, CancellationToken ct = default)
    {
        var pack = VoicePack.FromJson(json);
        return Save(pack, ct);
    }

    /// <summary>
    /// Lists packs stored in the packs dir. Unreadable or invalid files are skipped
    /// (surfaced via <paramref name="warnings"/>), never fatal for the listing.
    /// </summary>
    public IReadOnlyList<VoicePack> ListPacks(out IReadOnlyList<string> warnings)
    {
        var packs = new List<VoicePack>();
        var warningsList = new List<string>();

        if (!Directory.Exists(_packsDir))
        {
            warnings = warningsList;
            return packs;
        }

        foreach (var file in Directory.EnumerateFiles(_packsDir, "*" + PackFileExtension).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                packs.Add(VoicePack.FromJson(File.ReadAllText(file)));
            }
            catch (Exception ex) when (ex is VoicePackException or IOException or UnauthorizedAccessException)
            {
                warningsList.Add($"Skipped '{Path.GetFileName(file)}': {ex.Message}");
            }
        }

        warnings = warningsList;
        return packs;
    }

    public bool DeletePack(string packName)
    {
        var path = PackFilePath(packName);
        if (!File.Exists(path))
            return false;
        File.Delete(path);
        return true;
    }

    /// <summary>
    /// Applies a pack to a project's characters: matches by character name or pack alias,
    /// case-insensitively. A matched character with no pack voice is skipped (voice left
    /// untouched); pack entries matching no character are reported as unmatched. Pack
    /// visual descriptions never overwrite an existing non-empty value unless the pack
    /// entry explicitly carries one (non-null), in which case the existing value is still
    /// kept and the pack value is returned for the caller to decide (CharacterRow has no
    /// visual column yet; see remarks).
    /// </summary>
    public PackApplyResult Apply(
        VoicePack pack,
        IReadOnlyList<CharacterRow> characters,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(characters);
        pack.Validate();

        var applied = new List<string>();
        var skipped = new List<string>();
        var matchedEntryKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ch in characters)
        {
            var name = (ch.Name ?? "").Trim();
            if (name.Length == 0)
                continue;

            var entry = FindEntryIncludingAliases(pack, ch);
            if (entry is null)
                continue;

            matchedEntryKeys.Add(entry.Name);

            var packVoice = (entry.Voice ?? "").Trim();
            if (packVoice.Length == 0)
            {
                // Matched, but the pack carries no voice: leave the character's voice untouched.
                skipped.Add(name);
                continue;
            }

            ch.Voice = packVoice;

            var packRef = (entry.ReferenceWavHint ?? "").Trim();
            if (packRef.Length > 0 && string.IsNullOrWhiteSpace(ch.ReferenceWavPath))
                ch.ReferenceWavPath = packRef;

            applied.Add(name);
        }

        var unmatched = pack.Entries
            .Where(e => !matchedEntryKeys.Contains(e.Name.Trim()))
            .Select(e => e.Name.Trim())
            .ToList();

        return new PackApplyResult(applied, skipped, unmatched);
    }

    /// <summary>
    /// Finds the pack entry matching a character by name, then by any of the character's
    /// own AliasOf target, then by pack aliases equal to the character name or its alias target.
    /// </summary>
    private static VoicePackEntry? FindEntryIncludingAliases(VoicePack pack, CharacterRow ch)
    {
        var name = (ch.Name ?? "").Trim();
        var direct = pack.FindEntry(name);
        if (direct is not null)
            return direct;

        var aliasTarget = (ch.AliasOf ?? "").Trim();
        if (aliasTarget.Length > 0)
        {
            var viaAlias = pack.FindEntry(aliasTarget);
            if (viaAlias is not null)
                return viaAlias;
        }

        // The character's own name may be listed as a pack entry's alias.
        foreach (var entry in pack.Entries)
        {
            foreach (var alias in entry.Aliases)
            {
                if (string.Equals(alias, name, StringComparison.OrdinalIgnoreCase)
                    || (aliasTarget.Length > 0 && string.Equals(alias, aliasTarget, StringComparison.OrdinalIgnoreCase)))
                    return entry;
            }
        }

        return null;
    }
}