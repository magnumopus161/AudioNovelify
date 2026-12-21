namespace AudioNovelify.ImageStudio;

/// <summary>
/// Style preset appended to every generated prompt. Keep the string stable across a project:
/// it participates in the cache key and is a major driver of cross-scene consistency.
/// </summary>
public sealed record StylePreset(string Name, string PromptFragment)
{
    public static readonly StylePreset AnimeLightNovel = new(
        "anime-light-novel",
        "high-quality anime light novel illustration, vibrant colors, detailed background, " +
        "soft cinematic lighting, clean lineart, official character art style, no text, no watermark");

    public static readonly StylePreset Watercolor = new(
        "watercolor",
        "soft watercolor illustration, gentle pastel palette, hand-painted texture, " +
        "light novel insert illustration style, no text, no watermark");

    public string Fragment => PromptFragment ?? string.Empty;
}

/// <summary>
/// Everything a provider needs to generate one image. All fields are provider-agnostic;
/// providers map what they support and ignore the rest.
/// </summary>
public sealed record ImageRequest
{
    public required string Prompt { get; init; }
    public string NegativePrompt { get; init; } = string.Empty;
    public int Width { get; init; } = 1024;
    public int Height { get; init; } = 1024;
    /// <summary>-1 or null means "random". Only honored by seed-capable providers (ComfyUI/local).</summary>
    public long? Seed { get; init; }
    public StylePreset Style { get; init; } = StylePreset.AnimeLightNovel;
    /// <summary>Optional reference portrait (character sheet) for identity consistency, if the provider supports it.</summary>
    public string? ReferenceImagePath { get; init; }
    /// <summary>Logical id used for cache-key logging only.</summary>
    public string? CacheTag { get; init; }
}

/// <summary>Result of one generation: image bytes plus the mime type the provider reported.</summary>
public sealed record ImageResult(byte[] ImageBytes, string MimeType, string ProviderName)
{
    public int SizeBytes => ImageBytes.Length;
}

public sealed class ImageGenerationException : Exception
{
    public int? StatusCode { get; }
    public string ProviderName { get; }

    public ImageGenerationException(string provider, string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        ProviderName = provider;
        StatusCode = statusCode;
    }
}

/// <summary>
/// One image in, one image out. Implementations must be safe to call concurrently.
/// </summary>
public interface IImageProvider
{
    string Name { get; }
    Task<ImageResult> GenerateAsync(ImageRequest request, CancellationToken cancellationToken = default);
}