namespace AudioNovelify.Uno.Services;

/// <summary>
/// Resolves the image used for a scene during video export.
/// v1 is a folder-convention lookup; the ImageStudio adapter replaces this later.
/// </summary>
public interface ISceneImageProvider
{
    /// <summary>
    /// Returns the image path for a chunk, or null when no image is available
    /// (the caller then uses its placeholder). Never throws for missing files.
    /// </summary>
    string? ResolveImage(int chunkId);
}

/// <summary>
/// Manual-folder provider: looks for {folder}\{chunkId}.{ext} using the given
/// extensions (default png/jpg/jpeg/webp), then falls back to a single
/// placeholder file if present.
/// </summary>
public sealed class FolderSceneImageProvider : ISceneImageProvider
{
    private static readonly string[] DefaultExtensions = ["png", "jpg", "jpeg", "webp"];

    private readonly string _folder;
    private readonly IReadOnlyList<string> _extensions;
    private readonly string? _placeholder;

    /// <param name="folder">Directory scanned for per-chunk images.</param>
    /// <param name="placeholder">Single fallback image applied to every scene, or null.</param>
    /// <param name="extensions">Candidate extensions tried in order per chunk id.</param>
    public FolderSceneImageProvider(
        string folder,
        string? placeholder = null,
        IEnumerable<string>? extensions = null)
    {
        _folder = folder ?? throw new ArgumentException("Folder must be set.", nameof(folder));
        _extensions = (extensions ?? DefaultExtensions)
            .Select(e => e.TrimStart('.').ToLowerInvariant())
            .Where(e => e.Length > 0)
            .ToList();
        _placeholder = string.IsNullOrWhiteSpace(placeholder) ? null : placeholder;
    }

    /// <summary>File name convention for a chunk id, e.g. "0007.png".</summary>
    public static string ImageFileName(int chunkId) => $"{chunkId:D4}";

    public string? ResolveImage(int chunkId)
    {
        foreach (var ext in _extensions)
        {
            var candidate = Path.Combine(_folder, ImageFileName(chunkId) + "." + ext);
            try
            {
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException)
            {
                // Invalid path characters; skip this candidate.
            }
        }

        if (_placeholder is not null && File.Exists(_placeholder))
            return _placeholder;

        return null;
    }
}