using AudioNovelify.CostStudio;
using Xunit;

namespace AudioNovelify.CostStudio.Tests;

public sealed class BlobCacheTests : IDisposable
{
    private readonly string _root;

    public BlobCacheTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coststudio-cache-tests", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    private BlobCache NewCache() => new(_root);

    [Fact]
    public void SetThenGet_RoundTrips()
    {
        var cache = NewCache();
        var bytes = new byte[] { 1, 2, 3, 4, 5 };
        cache.Set(BlobCacheCategory.Tts, "abc123", bytes);

        Assert.True(cache.TryGet(BlobCacheCategory.Tts, "abc123", out var read));
        Assert.Equal(bytes, read);
    }

    [Fact]
    public void GetOnMiss_ReturnsFalseWithEmptyBytes()
    {
        var cache = NewCache();
        Assert.False(cache.TryGet(BlobCacheCategory.Tts, "missing", out var bytes));
        Assert.Empty(bytes);
    }

    [Fact]
    public void Exists_ReflectsStoredEntries()
    {
        var cache = NewCache();
        Assert.False(cache.Exists(BlobCacheCategory.Annotation, "k1"));
        cache.Set(BlobCacheCategory.Annotation, "k1", new byte[] { 9 });
        Assert.True(cache.Exists(BlobCacheCategory.Annotation, "k1"));
    }

    [Fact]
    public void EntriesAreIsolatedPerCategory()
    {
        var cache = NewCache();
        cache.Set(BlobCacheCategory.Tts, "samekey", new byte[] { 1 });
        Assert.False(cache.Exists(BlobCacheCategory.Image, "samekey"));
        Assert.False(cache.Exists(BlobCacheCategory.Annotation, "samekey"));
    }

    [Fact]
    public void Set_NeverOverwritesExistingEntry()
    {
        var cache = NewCache();
        var first = new byte[] { 1, 1, 1 };
        var second = new byte[] { 2, 2, 2 };

        var path1 = cache.Set(BlobCacheCategory.Image, "k", first);
        var path2 = cache.Set(BlobCacheCategory.Image, "k", second);

        Assert.Equal(path1, path2);
        cache.TryGet(BlobCacheCategory.Image, "k", out var read);
        Assert.Equal(first, read); // first writer wins
    }

    [Fact]
    public void Set_WritesAtomically_NoTempFilesLeftBehind()
    {
        var cache = NewCache();
        cache.Set(BlobCacheCategory.Tts, "k", new byte[] { 7 });
        var dir = cache.CategoryDirectory(BlobCacheCategory.Tts);
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp"));
    }

    [Fact]
    public void Set_EmptyBytes_Throws()
    {
        var cache = NewCache();
        Assert.Throws<ArgumentException>(() => cache.Set(BlobCacheCategory.Tts, "k", Array.Empty<byte>()));
    }

    [Fact]
    public void InvalidKey_Throws()
    {
        var cache = NewCache();
        Assert.Throws<ArgumentException>(() => cache.Set(BlobCacheCategory.Tts, "bad/key", new byte[] { 1 }));
        Assert.Throws<ArgumentException>(() => cache.Set(BlobCacheCategory.Tts, " ", new byte[] { 1 }));
    }

    [Fact]
    public void Constructor_RejectsEmptyRoot()
    {
        Assert.Throws<ArgumentException>(() => new BlobCache(""));
        Assert.Throws<ArgumentException>(() => new BlobCache("   "));
    }

    [Fact]
    public void SizeAccounting_ReportsStoredBytes()
    {
        var cache = NewCache();
        Assert.Equal(0, cache.GetSizeBytes(BlobCacheCategory.Tts));

        cache.Set(BlobCacheCategory.Tts, "a", new byte[100]);
        cache.Set(BlobCacheCategory.Tts, "b", new byte[250]);
        cache.Set(BlobCacheCategory.Image, "c", new byte[50]);

        Assert.Equal(350, cache.GetSizeBytes(BlobCacheCategory.Tts));
        Assert.Equal(50, cache.GetSizeBytes(BlobCacheCategory.Image));
        Assert.Equal(400, cache.GetSizeBytes(BlobCacheCategory.Annotation) + cache.GetSizeBytes(BlobCacheCategory.Tts) + cache.GetSizeBytes(BlobCacheCategory.Image));
        Assert.Equal(400, cache.GetTotalSizeBytes());
    }

    [Fact]
    public void EntryCount_ReflectsAllCategories()
    {
        var cache = NewCache();
        Assert.Equal(0, cache.GetEntryCount());
        cache.Set(BlobCacheCategory.Tts, "a", new byte[] { 1 });
        cache.Set(BlobCacheCategory.Annotation, "b", new byte[] { 2 });
        Assert.Equal(2, cache.GetEntryCount());
        Assert.Equal(1, cache.GetEntryCount(BlobCacheCategory.Annotation));
    }

    [Fact]
    public async Task GetOrSetAsync_HitsOnSecondCallAndSkipsFactory()
    {
        var cache = NewCache();
        var calls = 0;
        async Task<byte[]> Factory() { calls++; return await Task.FromResult(new byte[] { 3, 3 }); }

        var first = await cache.GetOrSetAsync(BlobCacheCategory.Image, "gk", Factory);
        var second = await cache.GetOrSetAsync(BlobCacheCategory.Image, "gk", Factory);

        Assert.False(first.FromCache);
        Assert.True(second.FromCache);
        Assert.Equal(1, calls);
        Assert.Equal(first.Bytes, second.Bytes);
        Assert.Equal(first.Path, second.Path);
    }

    [Fact]
    public void TrimToSize_EvictsOldestFirst_AndReturnsFreedBytes()
    {
        var cache = NewCache();
        cache.Set(BlobCacheCategory.Tts, "old", new byte[300]);
        Thread.Sleep(50);
        cache.Set(BlobCacheCategory.Tts, "new", new byte[300]);

        var freed = cache.TrimToSize(300);

        Assert.Equal(300, freed);
        Assert.False(cache.Exists(BlobCacheCategory.Tts, "old"));
        Assert.True(cache.Exists(BlobCacheCategory.Tts, "new"));
        Assert.True(cache.GetSizeBytes(BlobCacheCategory.Tts) <= 300);
    }

    [Fact]
    public void TrimToSize_NoOpWhenUnderCap()
    {
        var cache = NewCache();
        cache.Set(BlobCacheCategory.Tts, "k", new byte[10]);
        Assert.Equal(0, cache.TrimToSize(1000));
        Assert.True(cache.Exists(BlobCacheCategory.Tts, "k"));
    }

    [Fact]
    public void Paths_LiveUnderCategoryDirectories()
    {
        var cache = NewCache();
        var path = cache.GetPath(BlobCacheCategory.Annotation, "deadbeef", "json");
        Assert.StartsWith(cache.CategoryDirectory(BlobCacheCategory.Annotation), path);
        Assert.EndsWith(".json", path);
        Assert.Contains("annotation", path, StringComparison.OrdinalIgnoreCase);
    }
}