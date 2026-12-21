using System.Text;
using Xunit;

namespace AudioNovelify.ImageStudio.Tests;

public class ImageCacheStoreTests : IDisposable
{
    private readonly string _tempDir;

    public ImageCacheStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "an-images-cache-tests-" + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { /* best effort */ }
    }

    private static ImageRequest Req(string prompt = "same scene", long? seed = 7) => new()
    {
        Prompt = prompt,
        Seed = seed,
        Width = 1024,
        Height = 1024,
    };

    private sealed class FakeProvider : IImageProvider
    {
        public int CallCount;
        public byte[] Payload { get; set; } = Encoding.UTF8.GetBytes("generated-image-bytes");
        public string Name => "fake";

        public Task<ImageResult> GenerateAsync(ImageRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ImageResult(Payload, "image/png", Name));
        }
    }

    [Fact]
    public void ComputeKey_IsStableAndSensitive()
    {
        var k1 = ImageCacheStore.ComputeKey(Req(), "google-gemini");
        var k2 = ImageCacheStore.ComputeKey(Req(), "google-gemini");
        Assert.Equal(k1, k2);

        Assert.NotEqual(k1, ImageCacheStore.ComputeKey(Req("different"), "google-gemini"));
        Assert.NotEqual(k1, ImageCacheStore.ComputeKey(Req(seed: 8), "google-gemini"));
        Assert.NotEqual(k1, ImageCacheStore.ComputeKey(Req(), "comfyui"));
    }

    [Fact]
    public void Store_Then_TryGet_RoundTrips()
    {
        var store = new ImageCacheStore(_tempDir);
        var bytes = Encoding.UTF8.GetBytes("png-bytes");

        var path = store.Store(Req(), "fake", bytes);
        Assert.True(File.Exists(path));
        Assert.True(store.TryGet(Req(), "fake", out var loaded));
        Assert.Equal(bytes, loaded);
    }

    [Fact]
    public void Store_NeverOverwritesExistingCachedFile()
    {
        var store = new ImageCacheStore(_tempDir);
        var first = Encoding.UTF8.GetBytes("first");
        var second = Encoding.UTF8.GetBytes("second-WINS");

        var path = store.Store(Req(), "fake", first);
        store.Store(Req(), "fake", second); // must be ignored

        Assert.Equal(first, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task GetOrGenerate_GeneratesOnMiss_CachesOnHit()
    {
        var store = new ImageCacheStore(_tempDir);
        var provider = new FakeProvider();

        var first = await store.GetOrGenerateAsync(provider, Req());
        Assert.False(first.FromCache);
        Assert.Equal(1, provider.CallCount);

        var second = await store.GetOrGenerateAsync(provider, Req());
        Assert.True(second.FromCache);
        Assert.Equal(1, provider.CallCount); // provider NOT called again
        Assert.Equal(first.ImageBytes, second.ImageBytes);
        Assert.Equal(first.Path, second.Path);
    }

    [Fact]
    public async Task GetOrGenerate_DifferentRequest_GeneratesAgain()
    {
        var store = new ImageCacheStore(_tempDir);
        var provider = new FakeProvider();

        await store.GetOrGenerateAsync(provider, Req("scene A"));
        await store.GetOrGenerateAsync(provider, Req("scene B"));

        Assert.Equal(2, provider.CallCount);
    }

    [Fact]
    public void Store_RejectsEmptyBytes()
    {
        var store = new ImageCacheStore(_tempDir);
        Assert.Throws<ArgumentException>(() => store.Store(Req(), "fake", Array.Empty<byte>()));
    }

    [Fact]
    public void Constructor_RejectsEmptyDirectory()
    {
        Assert.Throws<ArgumentException>(() => new ImageCacheStore(""));
    }

    [Fact]
    public void TryGet_MissingFile_ReturnsFalse()
    {
        var store = new ImageCacheStore(_tempDir);
        Assert.False(store.TryGet(Req(), "fake", out _));
    }
}