using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioNovelify.ExportKit;

/// <summary>One resolved output file/folder for one target of an <see cref="ExportProfile"/>.</summary>
/// <param name="Target">Which artifact kind this slot serves.</param>
/// <param name="Path">Absolute (or given-root-relative) resolved path, collision-free.</param>
/// <param name="Directory">Containing directory (also the kind's folder).</param>
/// <param name="IsDirectory">True when the slot is a folder (podcast pack, M4B package dir).</param>
public sealed record ResolvedOutput(ExportTarget Target, string Path, string Directory, bool IsDirectory)
{
    /// <summary>Kind folder name relative to the outputs root (audio/video/subtitles/publish).</summary>
    public string FolderName => Path is null ? "" : System.IO.Path.GetFileName(Directory);
}

/// <summary>
/// The persisted record of one layout resolution: exactly where every artifact of a
/// profile lives, plus the profile and quality it was resolved with. Serialized as
/// <c>output-manifest.json</c> next to the outputs root by
/// <see cref="OutputLayout.ResolveAndCreate"/>.
/// </summary>
public sealed record OutputManifest
{
    /// <summary>File name (not path) of the manifest, written into the outputs root.</summary>
    public const string FileName = "output-manifest.json";

    public required string OutputsRoot { get; init; }
    public required string ProfileName { get; init; }
    public required string NamingTemplate { get; init; }
    public required DateTimeOffset ResolvedUtc { get; init; }
    public required int BitrateKbps { get; init; }
    public required int SampleRateHz { get; init; }
    public required double TargetLufs { get; init; }
    public required double TargetTruePeakDbtp { get; init; }
    public required IReadOnlyList<ResolvedOutput> Outputs { get; init; }

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>
/// Central answer to "where do outputs go": given the project's data directory and an
/// <see cref="ExportProfile"/>, resolves every artifact path under
/// <c>outputs\audio\ | outputs\video\ | outputs\subtitles\ | outputs\publish\</c>,
/// creates the directories, never overwrites an existing file (a numeric suffix is
/// appended instead), and can persist an <see cref="OutputManifest"/> JSON next to
/// the outputs root. Pure path math plus the CreateDirectory it is asked to do;
/// no file content is ever written here.
/// </summary>
public sealed class OutputLayout
{
    /// <summary>Folder names under the outputs root, per target kind.</summary>
    public static readonly IReadOnlyDictionary<ExportTarget, string> KindFolders =
        new Dictionary<ExportTarget, string>
        {
            [ExportTarget.AudioOnly] = "audio",
            [ExportTarget.AudioWithBgm] = "audio",
            [ExportTarget.Video] = "video",
            [ExportTarget.Subtitles] = "subtitles",
            [ExportTarget.M4b] = "publish",
            [ExportTarget.Podcast] = "publish",
        };

    /// <summary>Outputs root for a project data directory: <c>root\outputs</c>.</summary>
    public static string OutputsRootFor(string projectDataDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDataDir);
        return Path.Combine(projectDataDir, "outputs");
    }

    /// <summary>
    /// Resolves every target's path under <paramref name="projectDataDir"/>, creates all
    /// needed directories and the manifest file (unless <paramref name="writeManifest"/>
    /// is false). Never overwrites: when a resolved path already exists on disk, a
    /// numeric suffix (<c>-1</c>, <c>-2</c>, ...) is appended until the path is free.
    /// </summary>
    public OutputLayoutResolution ResolveAndCreate(
        string projectDataDir,
        ExportProfile profile,
        string project,
        DateTimeOffset? timestampUtc = null,
        bool writeManifest = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDataDir);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);

        var outputsRoot = OutputsRootFor(projectDataDir);
        Directory.CreateDirectory(outputsRoot);
        var stamp = timestampUtc ?? DateTimeOffset.UtcNow;

        var resolved = new List<ResolvedOutput>();
        foreach (var target in profile.Targets.Distinct())
        {
            if (!KindFolders.TryGetValue(target, out var folder))
                throw new ArgumentException($"Unknown export target: {target}.", nameof(profile));

            var dir = Path.Combine(outputsRoot, folder);
            Directory.CreateDirectory(dir);

            var fileName = profile.ResolveFileName(project, target, stamp);
            var isDirectory = target is ExportTarget.Podcast or ExportTarget.M4b;
            var extension = isDirectory ? string.Empty : ExtensionFor(target);
            var basePath = Path.Combine(dir, fileName + extension);
            var uniquePath = AvoidCollision(basePath, isDirectory);

            resolved.Add(new ResolvedOutput(target, uniquePath, Path.GetDirectoryName(uniquePath)!, isDirectory));
        }

        var manifest = new OutputManifest
        {
            OutputsRoot = outputsRoot,
            ProfileName = profile.Name,
            NamingTemplate = profile.NamingTemplate,
            ResolvedUtc = stamp,
            BitrateKbps = profile.Quality.BitrateKbps,
            SampleRateHz = profile.Quality.SampleRateHz,
            TargetLufs = profile.Quality.Loudness.IntegratedLufs,
            TargetTruePeakDbtp = profile.Quality.Loudness.TruePeakDbtp,
            Outputs = resolved,
        };

        if (writeManifest)
            WriteManifest(outputsRoot, manifest);

        return new OutputLayoutResolution(outputsRoot, manifest);
    }

    /// <summary>Writes (or rewrites) <see cref="OutputManifest.FileName"/> in the outputs root.</summary>
    public static void WriteManifest(string outputsRoot, OutputManifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputsRoot);
        ArgumentNullException.ThrowIfNull(manifest);

        Directory.CreateDirectory(outputsRoot);
        var path = Path.Combine(outputsRoot, OutputManifest.FileName);
        var json = JsonSerializer.Serialize(manifest, OutputManifest.JsonOptions);
        // Write to temp then move so a crash never leaves a half manifest.
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Reads back a manifest written by <see cref="WriteManifest"/>.</summary>
    public static OutputManifest ReadManifest(string manifestPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        return JsonSerializer.Deserialize<OutputManifest>(File.ReadAllText(manifestPath), OutputManifest.JsonOptions)
            ?? throw new InvalidDataException($"{Path.GetFileName(manifestPath)} is empty or invalid.");
    }

    /// <summary>
    /// Appends <c>-1</c>, <c>-2</c>, ... to the stem until the path does not exist.
    /// The first candidate is the plain base path, so the common case is unchanged.
    /// </summary>
    internal static string AvoidCollision(string basePath, bool isDirectory)
    {
        if (!File.Exists(basePath) && !Directory.Exists(basePath))
            return basePath;

        var dir = Path.GetDirectoryName(basePath)!;
        var stem = Path.GetFileNameWithoutExtension(basePath);
        var ext = Path.GetExtension(basePath);

        for (var i = 1; i < int.MaxValue; i++)
        {
            var candidate = Path.Combine(dir, $"{stem}-{i}{ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
        throw new IOException($"Could not find a free path for {basePath}.");
    }

    private static string ExtensionFor(ExportTarget target) => target switch
    {
        ExportTarget.AudioOnly => ".wav",
        ExportTarget.AudioWithBgm => ".wav",
        ExportTarget.Video => ".mp4",
        ExportTarget.Subtitles => ".srt",
        _ => string.Empty,
    };
}

/// <summary>Result of <see cref="OutputLayout.ResolveAndCreate"/>: root + manifest.</summary>
public sealed record OutputLayoutResolution(string OutputsRoot, OutputManifest Manifest)
{
    /// <summary>Looks up one resolved output by target kind; null when the profile skips it.</summary>
    public ResolvedOutput? For(ExportTarget target) =>
        Manifest.Outputs.FirstOrDefault(o => o.Target == target);
}