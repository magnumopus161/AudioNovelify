using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class DatasetStoreTests
{
    [Fact]
    public void Create_add_sample_and_reload_roundtrips()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var store = new DatasetProjectStore(root);
        store.Create("my_voice", "A warm male voice");
        store.AddSample("my_voice", "Hello world.", "cheerful");
        var loaded = store.Load("my_voice");
        Assert.Equal("A warm male voice", loaded.Description);
        Assert.Single(loaded.Rows);
        Assert.Equal("Hello world.", loaded.Rows[0].Text);
        Assert.True(File.Exists(store.SamplePath("my_voice", 0)));
        Directory.Delete(root, true);
    }
}
