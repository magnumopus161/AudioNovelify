namespace AudioNovelify.ExportKit;

/// <summary>
/// The artifact kinds an <see cref="ExportProfile"/> can ask for. Each kind maps to
/// exactly one path slot in <see cref="OutputLayout"/> and one output directory.
/// </summary>
public enum ExportTarget
{
    /// <summary>Plain merged narration wav (no music bed) — <c>outputs\audio\</c>.</summary>
    AudioOnly,

    /// <summary>Mixed narration + music bed wav — <c>outputs\audio\</c>.</summary>
    AudioWithBgm,

    /// <summary>MP4 slideshow video — <c>outputs\video\</c>.</summary>
    Video,

    /// <summary>SRT subtitle sidecar — <c>outputs\subtitles\</c>.</summary>
    Subtitles,

    /// <summary>M4B audiobook package — <c>outputs\publish\</c>.</summary>
    M4b,

    /// <summary>Podcast publish pack (MP3 + feed + notes) folder — <c>outputs\publish\</c>.</summary>
    Podcast,
}