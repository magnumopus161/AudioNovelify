using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AudioNovelify.AnnotationStudio;

/// <summary>
/// One annotation request whose output should be cacheable: the section text plus
/// the model identity. Text and model are length-prefixed into the canonical string
/// so no content can shift where the next field starts.
/// </summary>
/// <param name="Text">Exact section text being annotated.</param>
/// <param name="SectionIndex">Index of the section within the book (part of the key).</param>
/// <param name="ModelId">LLM model identity; a model swap must invalidate keys.</param>
public sealed record AnnotationCacheKey(
    string Text,
    int SectionIndex,
    string ModelId);

/// <summary>
/// Local content-addressed cache for annotation JSON. Content-keyed (SHA-256 over a
/// canonical, length-prefixed encoding of text + section index + model id), so the
/// same input always maps to the same entry and re-running annotation on an unchanged
/// section costs zero LLM calls. TTL-agnostic by design: entries are content-addressed,
/// never time-based.
/// </summary>
/// <remarks>
/// Mirrors <c>AudioNovelify.CostStudio.ContentKeyHasher</c> semantics (same canonical
/// encoding shape, same SHA-256 hex output). The wire format is duplicated locally
/// instead of referenced because CostStudio is not referenced by AnnotationStudio and
/// adding the reference would couple the two libraries' release cycles; the local copy
/// keeps the identical encoding so keys stay interchangeable. Wire format (UTF-8):
/// <c>anv-annotation-v1|len(text)|text|sectionIndex|len(modelId)|modelId</c>
/// </remarks>
public sealed class AnnotationCache
{
    /// <summary>Version prefix embedded in the hash input. Bump when the wire format changes.</summary>
    public const string SchemaPrefix = "anv-annotation-v1";

    private readonly ConcurrentDictionary<string, string> _store = new(StringComparer.Ordinal);

    /// <summary>Number of entries currently held.</summary>
    public int Count => _store.Count;

    /// <summary>
    /// Compute the stable cache key (lower-case hex SHA-256, 64 chars) for one
    /// annotation request. Pure: identical inputs always produce the same key.
    /// </summary>
    public static string ComputeKey(AnnotationCacheKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(BuildCanonicalString(key)));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Build the canonical string that is hashed. Exposed for tests and debugging;
    /// two keys produce identical canonical strings if and only if they hash identically.
    /// </summary>
    public static string BuildCanonicalString(AnnotationCacheKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var text = key.Text ?? string.Empty;
        var modelId = key.ModelId ?? string.Empty;
        var sb = new StringBuilder();
        sb.Append(SchemaPrefix).Append('|');
        sb.Append(text.Length).Append('|').Append(text).Append('|');
        sb.Append(key.SectionIndex.ToString(CultureInfo.InvariantCulture)).Append('|');
        sb.Append(modelId.Length).Append('|').Append(modelId);
        return sb.ToString();
    }

    /// <summary>Look up a cached annotation JSON string; false when absent.</summary>
    public bool TryGet(AnnotationCacheKey key, out string json)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _store.TryGetValue(ComputeKey(key), out json!);
    }

    /// <summary>Store an annotation JSON string under its content key (last write wins).</summary>
    public void Set(AnnotationCacheKey key, string json)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(json);
        _store[ComputeKey(key)] = json;
    }

    /// <summary>Remove one entry; false when it was not present.</summary>
    public bool Remove(AnnotationCacheKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _store.TryRemove(ComputeKey(key), out _);
    }

    /// <summary>Drop every entry (e.g. when the model id changes wholesale).</summary>
    public void Clear() => _store.Clear();
}
