using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioNovelify.SoundStage;

/// <summary>
/// One entry in library manifest.json: a mood or ambience asset with its
/// licensing metadata. Files whose license is not CC0 must carry an
/// attribution string or the entry is rejected at load time.
/// </summary>
public sealed record LibraryEntry(
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("tags")] IReadOnlyList<string> Tags,
    [property: JsonPropertyName("license")] string License,
    [property: JsonPropertyName("attribution")] string Attribution,
    [property: JsonPropertyName("sourceUrl")] string? SourceUrl = null)
{
    [JsonIgnore]
    public bool IsCc0 => License.Equals("CC0", StringComparison.OrdinalIgnoreCase)
        || License.Contains("public domain", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Loads mood.json-style manifest from a configurable library directory and
/// resolves SceneMood / ambience names to asset file paths. Missing files and
/// missing entries resolve to null so the mixer can degrade to voice only.
/// </summary>
public sealed class MoodLibrary
{
    public string LibraryDirectory { get; }

    private static string ResolvePath(string libraryDirectory, LibraryEntry entry)
    {
        var full = Path.Combine(libraryDirectory, entry.File);
        return File.Exists(full) ? full : string.Empty;
    }

    private readonly Dictionary<SceneMood, List<LibraryEntry>> _moods = new();
    private readonly Dictionary<string, List<LibraryEntry>> _ambiences = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<LibraryEntry>> _sfx = new(StringComparer.OrdinalIgnoreCase);

    private MoodLibrary(string libraryDirectory, IReadOnlyList<LibraryEntry> entries)
    {
        LibraryDirectory = libraryDirectory;
        foreach (var e in entries)
        {
            if (!e.IsCc0 && string.IsNullOrWhiteSpace(e.Attribution))
                throw new InvalidOperationException(
                    $"Library entry '{e.File}' has license '{e.License}' but no attribution; " +
                    "refusing to load (licensing-safe manifest required).");

            foreach (var tag in e.Tags)
            {
                switch (tag.ToLowerInvariant())
                {
                    case "mood":
                        break; // the file itself lives under mood/<name>
                    case "sfx":
                        if (!_sfx.TryGetValue(Path.GetFileNameWithoutExtension(e.File), out var slist))
                        {
                            slist = new List<LibraryEntry>();
                            _sfx[Path.GetFileNameWithoutExtension(e.File)] = slist;
                        }
                        slist.Add(e);
                        break;
                    default:
                        if (System.Enum.TryParse<SceneMood>(tag, ignoreCase: true, out var mood)
                            && mood != SceneMood.None)
                        {
                            if (!_moods.TryGetValue(mood, out var mlist))
                            {
                                mlist = new List<LibraryEntry>();
                                _moods[mood] = mlist;
                            }
                            mlist.Add(e);
                        }
                        else
                        {
                            if (!_ambiences.TryGetValue(tag, out var alist))
                            {
                                alist = new List<LibraryEntry>();
                                _ambiences[tag] = alist;
                            }
                            alist.Add(e);
                        }
                        break;
                }
            }
        }
    }

    public static MoodLibrary Load(string libraryDirectory)
    {
        if (string.IsNullOrWhiteSpace(libraryDirectory))
            throw new ArgumentException("Library directory must be set.", nameof(libraryDirectory));
        Directory.CreateDirectory(libraryDirectory);

        var manifestPath = Path.Combine(libraryDirectory, "manifest.json");
        var entries = new List<LibraryEntry>();
        if (File.Exists(manifestPath))
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            };
            entries = JsonSerializer.Deserialize<List<LibraryEntry>>(File.ReadAllText(manifestPath), options)
                ?? new List<LibraryEntry>();
        }
        return new MoodLibrary(libraryDirectory, entries);
    }

    /// <summary>
    /// Resolves a mood to an existing asset path, or null when the library has
    /// no entry (or the file is missing on disk). Never throws for missing assets.
    /// </summary>
    public string? ResolveMood(SceneMood mood)
    {
        if (mood == SceneMood.None || !_moods.TryGetValue(mood, out var list))
            return null;
        return FirstExisting(list);
    }

    /// <summary>Resolves an ambience tag (e.g. "rain") to an asset path, or null.</summary>
    public string? ResolveAmbience(string? ambience)
    {
        if (string.IsNullOrWhiteSpace(ambience) || !_ambiences.TryGetValue(ambience, out var list))
            return null;
        return FirstExisting(list);
    }

    /// <summary>Resolves an sfx asset key to an asset path, or null.</summary>
    public string? ResolveSfx(string assetKey)
    {
        if (string.IsNullOrWhiteSpace(assetKey) || !_sfx.TryGetValue(assetKey, out var list))
            return null;
        return FirstExisting(list);
    }

    private string? FirstExisting(List<LibraryEntry> list)
    {
        foreach (var e in list)
        {
            var path = ResolvePath(LibraryDirectory, e);
            if (path.Length > 0)
                return path;
        }
        return null; // entry exists but no file on disk: graceful miss
    }

    /// <summary>All non-CC0 attributions, for generating the app credits screen.</summary>
    public IReadOnlyList<string> DistinctAttributions()
    {
        var seen = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in _moods.Values.Concat(_ambiences.Values).Concat(_sfx.Values))
            foreach (var e in list)
                if (!e.IsCc0 && !string.IsNullOrWhiteSpace(e.Attribution))
                    seen.Add(e.Attribution);
        return seen.ToList();
    }
}