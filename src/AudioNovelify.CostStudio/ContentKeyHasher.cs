using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AudioNovelify.CostStudio;

/// <summary>
/// One generation request whose output should be cacheable. The four components are hashed
/// together to form the contract key used by every cache (annotation JSON, TTS chunk wavs,
/// images) and by the cost ledger's "this take is free" logic.
/// </summary>
/// <param name="Text">The exact content being rendered (chunk text, prompt, scene payload...).</param>
/// <param name="Speaker">Speaker / voice identity, or provider tag for images. Null == empty.</param>
/// <param name="Emotion">Emotion label or style tag driving the output. Null == empty.</param>
/// <param name="Parameters">
/// Deterministic render parameters (model name, voice id, speed, seed, size...). Entries are
/// serialized sorted by key with an explicit separator so that field order cannot affect the hash.
/// </param>
public sealed record ContentKeySpec(
    string Text,
    string? Speaker = null,
    string? Emotion = null,
    IReadOnlyDictionary<string, string>? Parameters = null);

/// <summary>
/// Stable SHA-256 content hash for a <see cref="ContentKeySpec"/>. This is THE contract key for
/// all caches and takes: identical inputs (in any parameter order) always produce the same key,
/// and any change to text, speaker, emotion, or a parameter changes it.
/// </summary>
/// <remarks>
/// Wire format (UTF-8, versioned so future changes can bump the prefix without colliding):
/// <c>anv-content-v1|len(text)|text|len(speaker)|speaker|len(emotion)|emotion|sorted(key=len(k):k=v;)</c>
/// Length prefixes make the encoding unambiguous: no separator character in any field can
/// shift where the next field starts.
/// </remarks>
public static class ContentKeyHasher
{
    /// <summary>Version prefix embedded in the hash input. Bump when the wire format changes.</summary>
    public const string SchemaPrefix = "anv-content-v1";

    /// <summary>Compute the stable cache key (lower-case hex SHA-256, 64 chars).</summary>
    public static string ComputeHash(ContentKeySpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(BuildCanonicalString(spec)));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Build the canonical string that is hashed. Exposed for tests and debugging; two specs
    /// produce identical canonical strings if and only if they hash identically.
    /// </summary>
    public static string BuildCanonicalString(ContentKeySpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var text = spec.Text ?? string.Empty;
        var speaker = spec.Speaker ?? string.Empty;
        var emotion = spec.Emotion ?? string.Empty;

        var sb = new StringBuilder();
        sb.Append(SchemaPrefix).Append('|');
        sb.Append(text.Length).Append('|').Append(text).Append('|');
        sb.Append(speaker.Length).Append('|').Append(speaker).Append('|');
        sb.Append(emotion.Length).Append('|').Append(emotion).Append('|');

        if (spec.Parameters is { Count: > 0 })
        {
            var entries = spec.Parameters
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => $"{p.Key.Length}:{p.Key}={p.Value}");
            sb.Append(string.Join(";", entries));
        }

        return sb.ToString();
    }
}

/// <summary>
/// Helper for building parameter dictionaries without worrying about dictionary-literal syntax.
/// </summary>
public static class ContentKeyParams
{
    /// <summary>Build an immutable parameter map from key/value pairs (last write wins per key).</summary>
    public static IReadOnlyDictionary<string, string> Of(params (string Key, string Value)[] entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in entries)
            map[k] = v ?? string.Empty;
        return map;
    }
}