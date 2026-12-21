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

    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("")]
    [InlineData("   ")]
    public void Invalid_names_are_rejected(string badName)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new DatasetProjectStore(root);
            Assert.Throws<ArgumentException>(() => store.Create(badName, "desc"));
            Assert.Throws<ArgumentException>(() => store.Load(badName));
            Assert.Throws<ArgumentException>(() => store.AddSample(badName, "text", "neutral"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void SaveAudio_validates_index_before_writing_file()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var store = new DatasetProjectStore(root);
        try
        {
            store.Create("my_voice", "desc");
            store.AddSample("my_voice", "One.", "neutral");

            Assert.Throws<ArgumentOutOfRangeException>(() => store.SaveAudio("my_voice", 5, new byte[] { 1 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => store.SaveAudio("my_voice", -1, new byte[] { 1 }));

            // No stray audio file was written for the rejected index.
            Assert.False(File.Exists(store.SamplePath("my_voice", 5)));

            // The valid index still works and keeps metadata consistent.
            store.SaveAudio("my_voice", 0, new byte[] { 82, 73, 70, 70 });
            var loaded = store.Load("my_voice");
            Assert.Equal("sample_0000.wav", loaded.Rows[0].AudioFile);
            Assert.True(File.Exists(store.SamplePath("my_voice", 0)));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
