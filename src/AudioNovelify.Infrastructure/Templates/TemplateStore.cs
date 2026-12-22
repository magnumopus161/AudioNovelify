using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioNovelify.Infrastructure.Templates;

/// <summary>
/// One suggested character for a project template: a character name mapped to a
/// voice hint (voice id / voice-pack name) and an emotion hint (default delivery mood).
/// Shape mirrors <c>CharacterRow</c> fields consumed by ProjectStore.UpsertCharacterAsync.
/// </summary>
public sealed record TemplateCastMember(
    string Name,
    string VoiceHint,
    string EmotionHint,
    string PersonaDescription = "",
    string Notes = "");

/// <summary>
/// One suggested scene-level sound cue for a template section. Mirrors the
/// AudioNovelify.UI SceneCueRecord / AnnotationStudio SceneCue sidecar format
/// (sectionIndex, mood, ambience, location, characters, imagePromptHint).
/// </summary>
public sealed record TemplateSceneCue(
    int SectionIndex,
    string Mood,
    string Ambience,
    string Location = "",
    IReadOnlyList<string> Characters = default!,
    string? ImagePromptHint = null);

/// <summary>
/// A project template: JSON document describing a starter project — sample novel
/// text, suggested cast (name -&gt; voice -&gt; emotion hints) and suggested scene cues
/// (mood/ambience per sample section). Loaded from disk by <see cref="TemplateStore"/>
/// and validated by <see cref="Validate"/>.
/// </summary>
public sealed record ProjectTemplate
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    public string Description { get; init; } = "";

    /// <summary>Sample novel text (raw, with paragraphs / section headers).</summary>
    [JsonPropertyName("sampleText")]
    public required string SampleText { get; init; }

    /// <summary>
    /// Default emotion used for script rows created from this template's sample text
    /// when a row carries no per-section override.
    /// </summary>
    [JsonPropertyName("defaultEmotion")]
    public string DefaultEmotion { get; init; } = "neutral";

    [JsonPropertyName("cast")]
    public IReadOnlyList<TemplateCastMember> Cast { get; init; } = [];

    [JsonPropertyName("sceneCues")]
    public IReadOnlyList<TemplateSceneCue> SceneCues { get; init; } = [];

    /// <summary>Validates identity fields and cue indices; throws on any problem.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
            throw new TemplateValidationException($"Template is missing an id. Name: '{Name}'.");
        if (string.IsNullOrWhiteSpace(Name))
            throw new TemplateValidationException($"Template '{Id}' is missing a name.");
        if (string.IsNullOrWhiteSpace(SampleText))
            throw new TemplateValidationException($"Template '{Id}' has empty sample text.");

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in Cast)
        {
            if (string.IsNullOrWhiteSpace(member.Name))
                throw new TemplateValidationException($"Template '{Id}' has a cast member without a name.");
            if (!seenNames.Add(member.Name.Trim()))
                throw new TemplateValidationException(
                    $"Template '{Id}' has duplicate cast member '{member.Name}'.");
        }

        var seenSections = new HashSet<int>();
        foreach (var cue in SceneCues)
        {
            if (cue.SectionIndex < 0)
                throw new TemplateValidationException(
                    $"Template '{Id}' has a scene cue with negative section index {cue.SectionIndex}.");
            if (!seenSections.Add(cue.SectionIndex))
                throw new TemplateValidationException(
                    $"Template '{Id}' has duplicate scene cues for section {cue.SectionIndex}.");
        }
    }
}

/// <summary>Raised when a template file fails validation.</summary>
public sealed class TemplateValidationException(string message) : Exception(message);

/// <summary>
/// Loads project templates from JSON files under a templates directory
/// (<c>%LocalAppData%\AudioNovelify\templates</c>, mirroring the StoragePaths
/// subfolder pattern used by the UI stores) and from the three built-in
/// templates embedded in this assembly. No network access: built-ins ship as
/// embedded resources; user templates are plain <c>*.json</c> files that override
/// or extend the built-ins by matching <see cref="ProjectTemplate.Id"/>.
/// </summary>
public sealed class TemplateStore
{
    public const string TemplatesSubfolder = "templates";
    public const string FileExtension = ".json";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly string? _directory;

    /// <summary>
    /// Creates a store over a templates directory (defaults to
    /// <c>%LocalAppData%\AudioNovelify\templates</c> when null or empty).
    /// </summary>
    public TemplateStore(string? directory = null)
    {
        _directory = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AudioNovelify",
                TemplatesSubfolder)
            : directory;
    }

    /// <summary>Directory the store reads user templates from.</summary>
    public string Directory => _directory;

    /// <summary>
    /// Returns the built-in templates embedded in this assembly, validated and
    /// in stable order (Vietnamese short story, English flash fiction, anime demo).
    /// </summary>
    public static IReadOnlyList<ProjectTemplate> BuiltInTemplates { get; } =
        LoadBuiltInFromAssembly(typeof(TemplateStore).Assembly);

    /// <summary>
    /// Lists all templates: built-ins plus validated user templates from the
    /// directory. A user template whose <c>id</c> matches a built-in replaces it.
    /// Invalid or corrupt user files are skipped with a warning trace (they never
    /// fail the whole listing); invalid built-ins throw (they are compile-time bugs).
    /// </summary>
    public IReadOnlyList<ProjectTemplate> ListAll()
    {
        var merged = new Dictionary<string, ProjectTemplate>(StringComparer.OrdinalIgnoreCase);
        foreach (var template in BuiltInTemplates)
            merged[template.Id] = template;

        if (System.IO.Directory.Exists(_directory))
        {
            foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "*" + FileExtension, SearchOption.TopDirectoryOnly)
                         .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var template = LoadFile(file);
                    merged[template.Id] = template;
                }
                catch (TemplateValidationException ex)
                {
                    System.Diagnostics.Trace.TraceWarning($"Skipping invalid template '{file}': {ex.Message}");
                }
                catch (JsonException ex)
                {
                    System.Diagnostics.Trace.TraceWarning($"Skipping unparseable template '{file}': {ex.Message}");
                }
            }
        }

        return merged.Values.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Finds one template (built-in first, then user directory) by id, or null.</summary>
    public ProjectTemplate? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        foreach (var builtIn in BuiltInTemplates)
        {
            if (string.Equals(builtIn.Id, id, StringComparison.OrdinalIgnoreCase))
                return builtIn;
        }

        var path = UserTemplatePath(id);
        if (File.Exists(path))
        {
            var template = LoadFile(path);
            template.Validate();
            return template;
        }

        return null;
    }

    /// <summary>Path a user template with this id would live at under the store directory.</summary>
    public string UserTemplatePath(string id) =>
        Path.Combine(_directory, id + FileExtension);

    /// <summary>Loads and validates one template JSON file (throws on missing/invalid).</summary>
    public static ProjectTemplate LoadFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Template file not found: {path}", path);

        var json = File.ReadAllText(path);
        var template = JsonSerializer.Deserialize<ProjectTemplate>(json, ReadOptions)
            ?? throw new TemplateValidationException($"Template file '{path}' deserialized to null.");
        template.Validate();
        return template;
    }

    /// <summary>
    /// Ensures the built-in templates all parse and validate (called by tests and
    /// by the store on first use of <see cref="BuiltInTemplates"/>).
    /// </summary>
    private static IReadOnlyList<ProjectTemplate> LoadBuiltInFromAssembly(System.Reflection.Assembly assembly)
    {
        var names = new[]
        {
            "AudioNovelify.Infrastructure.Templates.BuiltIn.vi_short_story.json",
            "AudioNovelify.Infrastructure.Templates.BuiltIn.en_flash_fiction.json",
            "AudioNovelify.Infrastructure.Templates.BuiltIn.demo_anime_scene.json",
        };

        var templates = new List<ProjectTemplate>(names.Length);
        foreach (var resourceName in names)
        {
            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new TemplateValidationException($"Built-in template resource '{resourceName}' is missing.");
            using var reader = new StreamReader(stream);
            var template = JsonSerializer.Deserialize<ProjectTemplate>(reader.ReadToEnd(), ReadOptions)
                ?? throw new TemplateValidationException($"Built-in template '{resourceName}' deserialized to null.");
            template.Validate();
            templates.Add(template);
        }

        return templates;
    }
}