using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioNovelify.Gateway;

/// <summary>
/// Honorific handling policy for translation. The policy is a rule the translator prompt
/// follows (see <see cref="LlmScriptTranslator"/>); it is never post-processed.
/// </summary>
public enum HonorificPolicy
{
    /// <summary>Keep honorifics verbatim (e.g. "sanji" stays "sanji").</summary>
    Keep,

    /// <summary>Drop honorifics entirely.</summary>
    Drop,

    /// <summary>Keep on first occurrence, gloss with a translation once, drop after.</summary>
    GlossOnce,

    /// <summary>Replace with the closest target-culture equivalent.</summary>
    Localize,
}

/// <summary>
/// A single character entry: the canonical source-language name, its target-language
/// rendering, and optional forbidden variant spellings that must not appear in output.
/// </summary>
public sealed class CharacterBibleEntry
{
    /// <summary>Canonical name as it appears in the source script.</summary>
    public string Name { get; set; } = "";

    /// <summary>Fixed target-language rendering (e.g. "Lin Yue" for "林月").</summary>
    public string TargetName { get; set; } = "";

    /// <summary>
    /// Known source-language variants of this character's name that must not leak through
    /// into translated output (nicknames, alternate romanizations, original script forms).
    /// </summary>
    public List<string> ForbiddenVariants { get; set; } = new();
}

/// <summary>
/// A single glossary term: source term and its required translation.
/// </summary>
public sealed class CharacterBibleGlossaryTerm
{
    public string Term { get; set; } = "";
    public string Translation { get; set; } = "";
}

/// <summary>
/// Per-project (or per-series) character bible for translation: fixed name mappings,
/// honorific policy, glossary, and free-form style notes. Serialized as JSON so it can
/// live beside the project or be edited by hand.
/// </summary>
public sealed class CharacterBible
{
    /// <summary>Optional series identifier this bible belongs to.</summary>
    public int? SeriesId { get; set; }

    /// <summary>Optional project identifier this bible belongs to.</summary>
    public int? ProjectId { get; set; }

    /// <summary>Source language (BCP-47 or simple tag), e.g. "zh".</summary>
    public string SourceLanguage { get; set; } = "";

    /// <summary>Target language (BCP-47 or simple tag), e.g. "en".</summary>
    public string TargetLanguage { get; set; } = "";

    /// <summary>Fixed character name mappings.</summary>
    public List<CharacterBibleEntry> Characters { get; set; } = new();

    /// <summary>Term-level glossary applied on top of character names.</summary>
    public List<CharacterBibleGlossaryTerm> Glossary { get; set; } = new();

    /// <summary>
    /// Honorific handling rule for the translation prompt. Serialized as its name string so
    /// hand-edited bibles stay readable.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public HonorificPolicy Honorifics { get; set; } = HonorificPolicy.Keep;

    /// <summary>Free-form register/style notes injected into the translation prompt.</summary>
    public string StyleNotes { get; set; } = "";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Looks up the fixed target-language name for a source name, if one is registered.
    /// Case-insensitive; empty or null lookups return null.
    /// </summary>
    public string? LookupTargetName(string? sourceName)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
            return null;

        foreach (var c in Characters)
        {
            if (string.Equals(c.Name, sourceName.Trim(), StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(c.TargetName))
            {
                return c.TargetName;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns all source-language forms (canonical name plus forbidden variants) for a
    /// character that have a non-empty target name. Used by the stray-name check.
    /// </summary>
    public IReadOnlyList<string> SourceFormsFor(string? sourceName)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
            return [];

        foreach (var c in Characters)
        {
            if (string.Equals(c.Name, sourceName.Trim(), StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(c.TargetName))
            {
                var forms = new List<string> { c.Name.Trim() };
                foreach (var v in c.ForbiddenVariants)
                {
                    var trimmed = v.Trim();
                    if (trimmed.Length > 0 && !forms.Contains(trimmed, StringComparer.Ordinal))
                        forms.Add(trimmed);
                }

                return forms;
            }
        }

        return [];
    }

    /// <summary>Renders the bible as indented JSON.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions);

    /// <summary>
    /// Parses a bible from JSON defensively: malformed or partially missing fields fall back
    /// to defaults instead of throwing. Invalid honorific policy strings fall back to
    /// <see cref="HonorificPolicy.Keep"/>.
    /// </summary>
    public static CharacterBible Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new CharacterBible();

        try
        {
            using var doc = JsonDocument.Parse(json);
            return FromElement(doc.RootElement);
        }
        catch (JsonException)
        {
            return new CharacterBible();
        }
    }

    private static CharacterBible FromElement(JsonElement root)
    {
        var bible = new CharacterBible();
        if (root.ValueKind != JsonValueKind.Object)
            return bible;

        if (root.TryGetProperty("seriesId", out var seriesEl) && seriesEl.TryGetInt32(out var seriesId))
            bible.SeriesId = seriesId;
        if (root.TryGetProperty("projectId", out var projectEl) && projectEl.TryGetInt32(out var projectId))
            bible.ProjectId = projectId;

        bible.SourceLanguage = GetString(root, "sourceLanguage");
        bible.TargetLanguage = GetString(root, "targetLanguage");
        bible.StyleNotes = GetString(root, "styleNotes");

        if (root.TryGetProperty("honorifics", out var honorificEl))
        {
            var raw = honorificEl.ValueKind == JsonValueKind.String ? honorificEl.GetString() : null;
            if (Enum.TryParse<HonorificPolicy>(raw, ignoreCase: true, out var policy))
                bible.Honorifics = policy;
        }

        if (root.TryGetProperty("characters", out var charsEl) && charsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in charsEl.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object)
                    continue;

                var entry = new CharacterBibleEntry
                {
                    Name = GetString(c, "name"),
                    TargetName = GetString(c, "targetName"),
                };

                if (c.TryGetProperty("forbiddenVariants", out var variantsEl)
                    && variantsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var v in variantsEl.EnumerateArray())
                    {
                        var variant = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(variant))
                            entry.ForbiddenVariants.Add(variant!.Trim());
                    }
                }

                if (!string.IsNullOrWhiteSpace(entry.Name))
                    bible.Characters.Add(entry);
            }
        }

        if (root.TryGetProperty("glossary", out var glossEl) && glossEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in glossEl.EnumerateArray())
            {
                if (g.ValueKind != JsonValueKind.Object)
                    continue;

                var term = new CharacterBibleGlossaryTerm
                {
                    Term = GetString(g, "term"),
                    Translation = GetString(g, "translation"),
                };

                if (!string.IsNullOrWhiteSpace(term.Term))
                    bible.Glossary.Add(term);
            }
        }

        return bible;
    }

    private static string GetString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";

    /// <summary>Loads a bible from a JSON file, or returns a fresh bible when the file is
    /// missing, unreadable, or corrupt.</summary>
    public static CharacterBible LoadFromFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new CharacterBible();

            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"Character bible '{path}' could not be read: {ex.Message}");
            return new CharacterBible();
        }
    }

    /// <summary>Saves the bible as JSON, creating the parent directory when needed.</summary>
    public static void SaveToFile(CharacterBible bible, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(path, bible.ToJson());
    }
}

/// <summary>
/// File-system store for per-project character bibles. Bibles live at
/// <c>{root}/{projectId}.bible.json</c>; the store is defensive: missing or corrupt files
/// load as empty bibles rather than failing the caller.
/// </summary>
public sealed class CharacterBibleStore(string root)
{
    private readonly object _lock = new();

    public string BiblePath(int projectId)
    {
        if (projectId <= 0)
            throw new ArgumentOutOfRangeException(nameof(projectId), "Project id must be positive.");

        return Path.Combine(root, $"{projectId}.bible.json");
    }

    public CharacterBible Load(int projectId)
    {
        lock (_lock)
        {
            return CharacterBible.LoadFromFile(BiblePath(projectId));
        }
    }

    public void Save(CharacterBible bible, int projectId)
    {
        lock (_lock)
        {
            CharacterBible.SaveToFile(bible, BiblePath(projectId));
        }
    }
}