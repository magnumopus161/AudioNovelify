namespace AudioNovelify.Core;

/// <summary>
/// File-backed pronunciation dictionary persistence: a per-series dictionary and a
/// per-project dictionary stored as JSON files, plus the resolved effective
/// dictionary (series base + project overrides, overrides win). Follows the
/// DatasetProjectStore file pattern (lock-guarded read-modify-write, path
/// validation against the root) so no new storage layer is introduced.
///
/// Note on the M3-A VoiceJson slot: SeriesCharacterRow.VoiceJson already carries a
/// reserved "pronunciation" key via SeriesStore.MergePronunciation. That slot is
/// per-CHARACTER; this store is the per-SERIES/per-PROJECT script-wide dictionary.
/// Both coexist; wiring notes describe when to bridge them.
/// </summary>
public sealed class PronunciationDictionaryStore
{
    private readonly string _root;
    private readonly object _lock = new();

    public PronunciationDictionaryStore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = root;
        Directory.CreateDirectory(root);
    }

    /// <summary>Root folder holding series/ dictionary files.</summary>
    public string Root => _root;

    /// <summary>Loads the series dictionary, or an empty dictionary when none exists.</summary>
    public PronunciationDictionary LoadSeries(int seriesId) =>
        LoadFile(SeriesPath(seriesId));

    /// <summary>Loads the project dictionary, or an empty dictionary when none exists.</summary>
    public PronunciationDictionary LoadProject(int projectId) =>
        LoadFile(ProjectPath(projectId));

    /// <summary>
    /// The effective dictionary for a project bound to a series: series entries as the
    /// base, project entries overriding any matching (language, surface). Null when the
    /// project has no series and no project dictionary of its own.
    /// </summary>
    public PronunciationDictionary? LoadEffective(int? projectId, int? seriesId)
    {
        var project = projectId is int pid ? LoadProject(pid) : null;
        var series = seriesId is int sid ? LoadSeries(sid) : null;
        if (project is null && series is null)
            return null;
        return PronunciationDictionary.Merge(series, project);
    }

    /// <summary>Saves the series dictionary (create-or-replace).</summary>
    public void SaveSeries(int seriesId, PronunciationDictionary dictionary)
    {
        ArgumentNullException.ThrowIfNull(dictionary);
        lock (_lock)
        {
            dictionary.Save(SeriesPath(seriesId));
        }
    }

    /// <summary>Saves the project dictionary (create-or-replace).</summary>
    public void SaveProject(int projectId, PronunciationDictionary dictionary)
    {
        ArgumentNullException.ThrowIfNull(dictionary);
        lock (_lock)
        {
            dictionary.Save(ProjectPath(projectId));
        }
    }

    /// <summary>Deletes the project dictionary file, if any.</summary>
    public bool DeleteProject(int projectId)
    {
        var path = ProjectPath(projectId);
        lock (_lock)
        {
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            return true;
        }
    }

    /// <summary>Deletes the series dictionary file, if any.</summary>
    public bool DeleteSeries(int seriesId)
    {
        var path = SeriesPath(seriesId);
        lock (_lock)
        {
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            return true;
        }
    }

    /// <summary>
    /// Convenience for the render pipeline: applies the effective dictionary for a
    /// project/series pair to script text. Returns the text unchanged (same instance)
    /// when nothing is configured or nothing matches.
    /// </summary>
    public string Preprocess(
        string text,
        int? projectId,
        int? seriesId,
        PronunciationMarkup markup = PronunciationMarkup.Plain)
    {
        var effective = LoadEffective(projectId, seriesId);
        return PronunciationTextPreprocessor.Apply(text, effective, markup);
    }

    // ---- Paths (validated against the store root, DatasetProjectStore pattern) ----

    public string SeriesPath(int seriesId)
    {
        if (seriesId < 0)
            throw new ArgumentOutOfRangeException(nameof(seriesId), "Series id must be non-negative.");
        return ResolveSafe(Path.Combine(_root, "series", $"series_{seriesId}.pronunciation.json"));
    }

    public string ProjectPath(int projectId)
    {
        if (projectId < 0)
            throw new ArgumentOutOfRangeException(nameof(projectId), "Project id must be non-negative.");
        return ResolveSafe(Path.Combine(_root, "projects", $"project_{projectId}.pronunciation.json"));
    }

    private static PronunciationDictionary LoadFile(string path) =>
        PronunciationDictionary.FromFile(path);

    private string ResolveSafe(string path)
    {
        var full = Path.GetFullPath(path);
        var rootFull = Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException($"Resolved path '{path}' escapes the store root.");
        return full;
    }
}