namespace AudioNovelify.CostStudio;

/// <summary>
/// Well-known cache categories. Each maps to a directory under the cache root.
/// </summary>
public enum BlobCacheCategory
{
    /// <summary>Annotation JSON produced by the annotation pipeline (M1 deterministic pass).</summary>
    Annotation,
    /// <summary>TTS-rendered chunk wavs (M1 chunk cache).</summary>
    Tts,
    /// <summary>Generated scene images (M2).</summary>
    Image,
}

/// <summary>
/// File-backed content-addressed blob cache. Layout: <c>{root}/{category}/{key}.{ext}</c>.
/// A cache hit returns the stored bytes; a store never overwrites an existing valid entry
/// (another concurrent writer may have won the race, and identical content hashes to the same
/// key so the winner's bytes are authoritative). Writes go to a temp file then move into place
/// so readers never observe a partial blob.
/// </summary>
/// <remarks>
/// Thread safety: individual operations are safe against each other via atomic move; the class
/// itself does not lock, so concurrent Get/Set of the same key resolves to "first writer wins"
/// which is exactly the never-overwrite contract.
/// </remarks>
public sealed class BlobCache
{
    private readonly string _root;

    public BlobCache(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new ArgumentException("Cache root is required.", nameof(root));
        _root = Path.GetFullPath(root);
    }

    /// <summary>The configured cache root (absolute).</summary>
    public string Root => _root;

    /// <summary>Directory for a category under the root.</summary>
    public string CategoryDirectory(BlobCacheCategory category) =>
        Path.Combine(_root, category.ToString().ToLowerInvariant());

    /// <summary>Full file path for a key inside a category. <paramref name="extension"/> excludes the dot.</summary>
    public string GetPath(BlobCacheCategory category, string key, string extension = "bin")
    {
        ValidateKey(key);
        if (string.IsNullOrWhiteSpace(extension))
            throw new ArgumentException("Extension is required.", nameof(extension));
        return Path.Combine(CategoryDirectory(category), key + "." + extension.TrimStart('.'));
    }

    /// <summary>Whether a valid (non-empty) entry exists for the key.</summary>
    public bool Exists(BlobCacheCategory category, string key)
    {
        try
        {
            var path = GetPath(category, key);
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Read the stored bytes for a key. Returns false on miss or unreadable entry.</summary>
    public bool TryGet(BlobCacheCategory category, string key, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (!Exists(category, key)) return false;
        try
        {
            bytes = File.ReadAllBytes(GetPath(category, key));
            return bytes.Length > 0;
        }
        catch (IOException)
        {
            bytes = Array.Empty<byte>();
            return false;
        }
    }

    /// <summary>
    /// Store bytes under the key. Never overwrites an existing valid entry: if the key already
    /// resolves to a file, the existing bytes win and this call is a no-op. Returns the path
    /// actually used (existing file on no-op, new file otherwise).
    /// </summary>
    public string Set(BlobCacheCategory category, string key, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0)
            throw new ArgumentException("Cannot cache an empty blob.", nameof(bytes));

        var path = GetPath(category, key);
        Directory.CreateDirectory(CategoryDirectory(category));

        // Fast path: already cached. Never overwrite.
        if (Exists(category, key))
            return path;

        // Atomic write: temp file alongside the target, then move into place.
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            if (File.Exists(path))
            {
                // Lost the race to a concurrent writer; theirs wins.
                File.Delete(tempPath);
                return path;
            }
            File.Move(tempPath, path);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best effort */ }
            throw;
        }

        return path;
    }

    /// <summary>Get-or-set: return cached bytes on hit, otherwise write <paramref name="writeFactory"/> result and return it.</summary>
    public async Task<BlobCacheOutcome> GetOrSetAsync(
        BlobCacheCategory category,
        string key,
        Func<Task<byte[]>> writeFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writeFactory);
        if (TryGet(category, key, out var cached))
            return new BlobCacheOutcome(cached, FromCache: true, GetPath(category, key));

        var bytes = await writeFactory().ConfigureAwait(false);
        var path = Set(category, key, bytes);
        return new BlobCacheOutcome(bytes, FromCache: false, path);
    }

    /// <summary>Total bytes currently stored across all categories.</summary>
    public long GetTotalSizeBytes() => GetSizeBytes(BlobCacheCategory.Annotation)
        + GetSizeBytes(BlobCacheCategory.Tts)
        + GetSizeBytes(BlobCacheCategory.Image);

    /// <summary>Total bytes stored in one category (0 if the directory does not exist).</summary>
    public long GetSizeBytes(BlobCacheCategory category)
    {
        var dir = CategoryDirectory(category);
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; }
            catch (IOException) { /* vanished mid-scan; skip */ }
        }
        return total;
    }

    /// <summary>Entry count across all categories.</summary>
    public int GetEntryCount() => GetEntryCount(BlobCacheCategory.Annotation)
        + GetEntryCount(BlobCacheCategory.Tts)
        + GetEntryCount(BlobCacheCategory.Image);

    /// <summary>Entry count in one category (0 if the directory does not exist).</summary>
    public int GetEntryCount(BlobCacheCategory category)
    {
        var dir = CategoryDirectory(category);
        if (!Directory.Exists(dir)) return 0;
        try { return Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories).Count(); }
        catch (IOException) { return 0; }
    }

    /// <summary>
    /// Remove entries until the cache is at or below <paramref name="maxBytes"/>, evicting the
    /// oldest (last-write-time) entries first. Entries newer than the cap are left alone; if a
    /// single entry already exceeds the cap it is deleted to guarantee the postcondition.
    /// Returns bytes freed.
    /// </summary>
    public long TrimToSize(long maxBytes)
    {
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));

        long total = GetTotalSizeBytes();
        if (total <= maxBytes) return 0;

        var entries = EnumerateAllEntries()
            .OrderBy(e => e.LastWriteTimeUtc)
            .ToList();

        long freed = 0;
        foreach (var entry in entries)
        {
            if (total <= maxBytes) break;
            try
            {
                File.Delete(entry.FilePath);
                total -= entry.Length;
                freed += entry.Length;
            }
            catch (IOException) { /* vanished or locked; skip */ }
        }
        return freed;
    }

    private IEnumerable<CachedEntry> EnumerateAllEntries()
    {
        foreach (BlobCacheCategory category in Enum.GetValues<BlobCacheCategory>())
        {
            var dir = CategoryDirectory(category);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                var entry = TryStatEntry(file);
                if (entry is not null) yield return entry;
            }
        }
    }

    private static CachedEntry? TryStatEntry(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return new CachedEntry(file, info.Length, info.LastWriteTimeUtc);
        }
        catch (IOException) { return null; /* vanished mid-scan; skip */ }
    }

    private sealed record CachedEntry(string FilePath, long Length, DateTime LastWriteTimeUtc);

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Cache key is required.", nameof(key));
        foreach (var c in key)
        {
            // Keys are content hashes; keep the filename space to hex + [A-Za-z0-9._-].
            if (!char.IsAsciiLetterOrDigit(c) && c != '.' && c != '_' && c != '-')
                throw new ArgumentException(
                    $"Cache key contains invalid character '{c}'. Keys must be filesystem-safe.", nameof(key));
        }
    }

    public sealed record BlobCacheOutcome(byte[] Bytes, bool FromCache, string Path);
}