namespace AudioNovelify.ChapterLib;

/// <summary>
/// Resolves a chapter image for each marker when an image folder is provided: for a
/// marker with an explicit <see cref="ChapterMarker.ChapterImagePath"/> the file must
/// exist; otherwise the folder is searched for <c>chapter{N}.png|jpg|jpeg|webp</c>
/// (N is the 1-based chapter number). Pure file lookup; no process launching.
/// </summary>
public sealed class ChapterImageStore
{
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".webp"];

    /// <summary>Optional image folder; null disables image lookup.</summary>
    public string? ImageFolder { get; }

    public ChapterImageStore(string? imageFolder = null)
    {
        ImageFolder = string.IsNullOrWhiteSpace(imageFolder) ? null : imageFolder.Trim();
    }

    /// <summary>
    /// Resolves the image path for each marker, in marker order. Markers without a
    /// usable image map to null (the M4B simply has no picture for that chapter).
    /// </summary>
    public IReadOnlyList<string?> ResolveImages(IReadOnlyList<ChapterMarker> chapters)
    {
        ArgumentNullException.ThrowIfNull(chapters);

        var result = new string?[chapters.Count];
        for (var i = 0; i < chapters.Count; i++)
        {
            var chapter = chapters[i];

            if (!string.IsNullOrWhiteSpace(chapter.ChapterImagePath))
            {
                result[i] = File.Exists(chapter.ChapterImagePath) ? chapter.ChapterImagePath : null;
                continue;
            }

            if (ImageFolder is null)
                continue;

            var chapterNumber = (chapter.Index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var ext in Extensions)
            {
                var candidate = Path.Combine(ImageFolder, "chapter" + chapterNumber + ext);
                if (File.Exists(candidate))
                {
                    result[i] = candidate;
                    break;
                }
            }
        }

        return result;
    }
}

/// <summary>One resolved picture input for the M4B encode.</summary>
/// <param name="ChapterIndex">Zero-based chapter this picture belongs to.</param>
/// <param name="ImagePath">Existing image file on disk.</param>
public sealed record ChapterImage(int ChapterIndex, string ImagePath);