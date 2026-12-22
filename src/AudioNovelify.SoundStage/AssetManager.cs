using System.Text.Json;

namespace AudioNovelify.SoundStage;

/// <summary>One problem found while validating a library directory.</summary>
/// <param name="Code">Stable machine-readable code, e.g. 'corrupt-file'.</param>
/// <param name="File">Library-relative file path, when the issue is about a file.</param>
/// <param name="Message">Human-readable description.</param>
public sealed record AssetIssue(string Code, string? File, string Message)
{
    public static readonly string[] KnownCodes =
    {
        AssetIssueCodes.CorruptFile,
        AssetIssueCodes.TooShort,
        AssetIssueCodes.MissingManifestEntry,
        AssetIssueCodes.MissingFile,
        AssetIssueCodes.OrphanFile,
        AssetIssueCodes.DuplicateTags,
        AssetIssueCodes.MissingLicense,
    };
}

/// <summary>Stable issue codes produced by <see cref="AssetManager.Validate"/>.</summary>
public static class AssetIssueCodes
{
    /// <summary>WAV file present but cannot be decoded by NAudio.</summary>
    public const string CorruptFile = "corrupt-file";

    /// <summary>WAV decodes but is shorter than <see cref="AssetManager.MinDurationSeconds"/>.</summary>
    public const string TooShort = "too-short";

    /// <summary>File exists on disk but has no manifest.json entry.</summary>
    public const string MissingManifestEntry = "missing-manifest-entry";

    /// <summary>Manifest entry exists but the file is absent from disk.</summary>
    public const string MissingFile = "missing-file";

    /// <summary>Manifest entry whose file is not a .wav.</summary>
    public const string OrphanFile = "orphan-file";

    /// <summary>Same tag appears on multiple entries.</summary>
    public const string DuplicateTags = "duplicate-tags";

    /// <summary>Entry has an empty license field.</summary>
    public const string MissingLicense = "missing-license";
}

/// <summary>Result of <see cref="AssetManager.Validate"/> over a library directory.</summary>
public sealed record AssetValidationReport(
    string LibraryDirectory,
    int FileCount,
    int ManifestEntryCount,
    IReadOnlyList<AssetIssue> Issues)
{
    /// <summary>True when the library has zero issues (usable as-is).</summary>
    public bool IsClean => Issues.Count == 0;

    /// <summary>Issues grouped by code, for quick triage in UI.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<AssetIssue>> IssuesByCode =>
        Issues.GroupBy(i => i.Code).ToDictionary(g => g.Key, g => (IReadOnlyList<AssetIssue>)g.ToList());
}

/// <summary>Outcome of validating a candidate import before copying anything.</summary>
/// <param name="Ok">True when the import may proceed.</param>
/// <param name="TargetFileName">The library-relative file name the import would use.</param>
/// <param name="DurationSeconds">Decoded duration, when the file was readable.</param>
/// <param name="Error">Reasons to show the user; empty when <paramref name="Ok"/>.</param>
public sealed record ImportValidation(
    bool Ok,
    string? TargetFileName,
    double? DurationSeconds,
    IReadOnlyList<string> Errors);

/// <summary>
/// Lists, imports and validates assets in a BGM library directory. Read-only
/// except for <see cref="Import"/>; all validation logic is deterministic and
/// free of UI dependencies.
/// </summary>
public sealed class AssetManager
{
    /// <summary>Minimum accepted duration for a usable bed, in seconds.</summary>
    public const double MinDurationSeconds = 5.0;

    private static readonly string[] SupportedExtensions = { ".wav" };

    /// <summary>Directory the manager operates on.</summary>
    public string LibraryDirectory { get; }

    public AssetManager(string libraryDirectory)
    {
        if (string.IsNullOrWhiteSpace(libraryDirectory))
            throw new ArgumentException("Library directory must be set.", nameof(libraryDirectory));
        LibraryDirectory = libraryDirectory;
    }

    /// <summary>
    /// All .wav files under the library root, library-relative paths,
    /// sorted; manifest.json is excluded.
    /// </summary>
    public IReadOnlyList<string> ListWavFiles()
    {
        if (!Directory.Exists(LibraryDirectory))
            return Array.Empty<string>();

        return Directory
            .EnumerateFiles(LibraryDirectory, "*.wav", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(LibraryDirectory, p).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Reads manifest.json into typed entries. Missing manifest yields an
    /// empty list (never throws); malformed JSON throws a clear exception.
    /// </summary>
    public IReadOnlyList<LibraryEntry> ReadManifest()
    {
        var manifestPath = Path.Combine(LibraryDirectory, SeedLibrary.ManifestFileName);
        if (!File.Exists(manifestPath))
            return Array.Empty<LibraryEntry>();

        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        return JsonSerializer.Deserialize<List<LibraryEntry>>(File.ReadAllText(manifestPath), options)
            ?? new List<LibraryEntry>();
    }

    /// <summary>
    /// Full library validation: every wav decodes via NAudio and lasts at
    /// least <see cref="MinDurationSeconds"/>, every entry's file exists, every
    /// file has an entry, tags are not shared across entries, and licenses are
    /// non-empty. Deterministic; safe to call repeatedly.
    /// </summary>
    public AssetValidationReport Validate()
    {
        var issues = new List<AssetIssue>();
        var files = ListWavFiles();
        var entries = ReadManifest();

        var manifestByFile = new Dictionary<string, LibraryEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.File))
            {
                issues.Add(new AssetIssue(AssetIssueCodes.MissingManifestEntry, null,
                    "Manifest entry with empty 'file' field."));
                continue;
            }

            var normalized = entry.File.Replace('\\', '/');
            manifestByFile[normalized] = entry;

            if (string.IsNullOrWhiteSpace(entry.License))
                issues.Add(new AssetIssue(AssetIssueCodes.MissingLicense, normalized,
                    $"Entry '{normalized}' has an empty license field."));

            if (!SupportedExtensions.Contains(Path.GetExtension(normalized).ToLowerInvariant()))
                issues.Add(new AssetIssue(AssetIssueCodes.OrphanFile, normalized,
                    $"Manifest entry '{normalized}' is not a supported audio file (.wav)."));

            if (!File.Exists(Path.Combine(LibraryDirectory, normalized)))
                issues.Add(new AssetIssue(AssetIssueCodes.MissingFile, normalized,
                    $"Manifest entry '{normalized}' points at a file that does not exist."));
        }

        // Manifest entries whose file is missing are already reported; files
        // without a manifest entry are orphans.
        foreach (var file in files)
        {
            if (!manifestByFile.ContainsKey(file))
                issues.Add(new AssetIssue(AssetIssueCodes.MissingManifestEntry, file,
                    $"File '{file}' has no manifest entry."));
        }

        // Duplicate tags across entries (a tag must identify one asset class).
        var tagOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            foreach (var tag in entry.Tags ?? Array.Empty<string>())
            {
                var key = tag.Trim();
                if (key.Length == 0) continue;
                if (tagOwners.TryGetValue(key, out var owner))
                    issues.Add(new AssetIssue(AssetIssueCodes.DuplicateTags, entry.File,
                        $"Tag '{key}' is used by both '{owner}' and '{entry.File}'."));
                else
                    tagOwners[key] = entry.File;
            }
        }

        // Decode every file on disk.
        foreach (var file in files)
        {
            var fullPath = Path.Combine(LibraryDirectory, file);
            try
            {
                using var reader = new NAudio.Wave.AudioFileReader(fullPath);
                var duration = reader.TotalTime.TotalSeconds;
                if (duration < MinDurationSeconds)
                    issues.Add(new AssetIssue(AssetIssueCodes.TooShort, file,
                        $"'{file}' is {duration:F1}s; minimum is {MinDurationSeconds:F0}s."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or InvalidDataException or ArgumentOutOfRangeException or InvalidOperationException
                or FormatException or ArgumentException or NAudio.MediaFoundation.MediaFoundationException)
            {
                issues.Add(new AssetIssue(AssetIssueCodes.CorruptFile, file,
                    $"'{file}' could not be decoded: {ex.Message}"));
            }
        }

        return new AssetValidationReport(LibraryDirectory, files.Count, entries.Count, issues);
    }

    /// <summary>
    /// Pure validation of a candidate import: checks the source file exists
    /// and decodes, enforces the minimum duration, requires a non-empty tag
    /// list, and requires a non-empty license (attribution required for
    /// non-CC0 licenses, matching MoodLibrary's licensing gate). Does NOT
    /// touch the library directory; use <see cref="Import"/> to commit.
    /// </summary>
    public static ImportValidation ValidateImport(
        string sourceWavPath,
        IReadOnlyList<string>? tags,
        string license,
        string? attribution = null,
        string? targetFileName = null)
    {
        var errors = new List<string>();
        var target = string.IsNullOrWhiteSpace(targetFileName)
            ? Path.GetFileName(sourceWavPath ?? string.Empty)
            : targetFileName!.Replace('\\', '/');

        if (string.IsNullOrWhiteSpace(sourceWavPath) || !File.Exists(sourceWavPath))
            errors.Add($"Source file not found: '{sourceWavPath}'.");
        else if (!string.Equals(Path.GetExtension(sourceWavPath), ".wav", StringComparison.OrdinalIgnoreCase))
            errors.Add("Only .wav imports are supported.");

        if (tags is null || tags.Count(t => !string.IsNullOrWhiteSpace(t)) == 0)
            errors.Add("At least one tag is required.");

        if (string.IsNullOrWhiteSpace(license))
            errors.Add("A license field is required (use 'CC0' for public-domain work).");
        else if (!LibraryLicenseHelpers.IsCc0(license) && string.IsNullOrWhiteSpace(attribution))
            errors.Add($"License '{license}' is not CC0/public-domain; an attribution string is required.");

        double? duration = null;
        if (File.Exists(sourceWavPath ?? string.Empty))
        {
            try
            {
                using var reader = new NAudio.Wave.AudioFileReader(sourceWavPath!);
                duration = reader.TotalTime.TotalSeconds;
                if (duration < MinDurationSeconds)
                    errors.Add($"Audio is {duration:F1}s; minimum is {MinDurationSeconds:F0}s.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or InvalidDataException or ArgumentOutOfRangeException or InvalidOperationException
                or FormatException or ArgumentException or NAudio.MediaFoundation.MediaFoundationException)
            {
                errors.Add($"File could not be decoded as audio: {ex.Message}");
            }
        }

        return new ImportValidation(errors.Count == 0, target, duration, errors);
    }

    /// <summary>
    /// Commits a validated import: copies the source wav into the library and
    /// appends a manifest entry. Validates first (see <see cref="ValidateImport"/>);
    /// a failed validation throws <see cref="InvalidDataException"/> and writes
    /// nothing. Overwrites an existing manifest entry for the same file name.
    /// </summary>
    public string Import(
        string sourceWavPath,
        IReadOnlyList<string>? tags,
        string license,
        string? attribution = null,
        string? targetFileName = null)
    {
        var check = ValidateImport(sourceWavPath, tags, license, attribution, targetFileName);
        if (!check.Ok)
            throw new InvalidDataException("Import rejected: " + string.Join(" ", check.Errors));

        Directory.CreateDirectory(LibraryDirectory);
        var target = check.TargetFileName!;
        var destPath = Path.Combine(LibraryDirectory, target);
        var destDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(destDir))
            Directory.CreateDirectory(destDir);
        File.Copy(sourceWavPath, destPath, overwrite: true);

        var entries = ReadManifest().ToList();
        entries.RemoveAll(e => string.Equals(e.File, target, StringComparison.OrdinalIgnoreCase));
        entries.Add(new LibraryEntry(
            target,
            tags!.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList(),
            license.Trim(),
            (attribution ?? string.Empty).Trim(),
            null));

        var manifestPath = Path.Combine(LibraryDirectory, SeedLibrary.ManifestFileName);
        File.WriteAllText(manifestPath,
            JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
        return destPath;
    }

    /// <summary>
    /// Copies a license string check into one place so MoodLibrary semantics
    /// (CC0 or contains 'public domain') are shared.
    /// </summary>
    private static class LibraryLicenseHelpers
    {
        public static bool IsCc0(string license) =>
            license.Equals("CC0", StringComparison.OrdinalIgnoreCase)
            || license.Contains("public domain", StringComparison.OrdinalIgnoreCase);
    }
}