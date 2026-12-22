using System.Text.Json;

namespace AudioNovelify.AnnotationStudio;

/// <summary>
/// Thin content-addressed cache wrapper around the section annotation LLM call path.
/// The actual call is injected as a delegate, so no dependency on the Gateway client:
/// wiring into <c>SectionAnnotationRunner</c> is a one-line change documented in
/// <c>integration-notes.md</c>.
/// </summary>
/// <remarks>
/// The cache key covers (section text, section index, model id). The value cached is
/// the RAW model output (the annotation JSON string) exactly as the delegate returned
/// it; on a hit the wrapper returns that string and the delegate is not invoked, so
/// re-annotating an unchanged section costs zero LLM calls. Callers parse the returned
/// string with their existing parser (AnnotationPromptBuilder.TryParse in production),
/// keeping parse behavior identical between the hit and miss paths.
/// <para>
/// Caching policy: only successful delegate results are cached. If the delegate returns
/// null/empty or throws, nothing is stored and the next run retries the model — a
/// degraded answer must never be frozen into the cache.
/// </para>
/// </remarks>
public sealed class SectionAnnotationCache(
    AnnotationCache cache,
    string modelId,
    Func<AnnotationCacheKey, CancellationToken, Task<string?>> annotate)
{
    private readonly AnnotationCache _cache = cache ?? throw new ArgumentNullException(nameof(cache));
    private readonly string _modelId = modelId ?? throw new ArgumentNullException(nameof(modelId));
    private readonly Func<AnnotationCacheKey, CancellationToken, Task<string?>> _annotate =
        annotate ?? throw new ArgumentNullException(nameof(annotate));

    /// <summary>Delegate invocations (LLM calls actually made) since construction.</summary>
    public int MissCount { get; private set; }

    /// <summary>Cache hits (delegate skipped) since construction.</summary>
    public int HitCount { get; private set; }

    /// <summary>
    /// Annotate one section: return the cached annotation JSON when the content key
    /// (text + section index + model id) was seen before, otherwise invoke the
    /// injected annotate delegate, cache a non-empty successful result, and return it.
    /// </summary>
    public async Task<string?> AnnotateAsync(
        string sectionText,
        int sectionIndex,
        CancellationToken ct = default)
    {
        if (sectionText is null) throw new ArgumentNullException(nameof(sectionText));

        var key = new AnnotationCacheKey(sectionText, sectionIndex, _modelId);
        if (_cache.TryGet(key, out var hit))
        {
            HitCount++;
            return hit;
        }

        MissCount++;
        var raw = await _annotate(key, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(raw))
            _cache.Set(key, raw);

        return raw;
    }
}