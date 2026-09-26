using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

[Collection(AppPathsCollection.Name)]
public sealed class DesignLibraryTests : IDisposable
{
    private readonly string _temp =
        Path.Combine(Path.GetTempPath(), "an-dl-" + Guid.NewGuid().ToString("N")[..8]);

    public DesignLibraryTests()
    {
        AppPaths.OverridableRoot = _temp;
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        AppPaths.OverridableRoot = AppPaths.Root;
        try { Directory.Delete(_temp, true); } catch { }
    }

    [Fact]
    public void Load_is_empty_when_no_manifest()
    {
        Assert.Empty(new DesignLibrary().Load());
    }

    [Fact]
    public void Create_then_load_round_trips()
    {
        var lib = new DesignLibrary();
        var made = lib.Create("narrator_warm", "warm low male", "The road was long.", new byte[] { 1, 2, 3 });

        var loaded = lib.Load();
        Assert.Single(loaded);
        Assert.Equal(made.Id, loaded[0].Id);
        Assert.Equal("narrator_warm", loaded[0].Name);
        Assert.Equal("warm low male", loaded[0].Description);
        Assert.Equal("The road was long.", loaded[0].SampleText);
        Assert.True(File.Exists(Path.Combine(AppPaths.DesignedVoiceDir, made.AudioFile)));
    }

    [Fact]
    public void Create_appends_rather_than_replaces()
    {
        var lib = new DesignLibrary();
        lib.Create("a", "d1", "t1", new byte[] { 1 });
        lib.Create("b", "d2", "t2", new byte[] { 2 });
        Assert.Equal(2, lib.Load().Count);
    }

    [Fact]
    public void Delete_removes_the_entry_and_the_wav()
    {
        var lib = new DesignLibrary();
        var made = lib.Create("gone", "d", "t", new byte[] { 1 });
        var wav = Path.Combine(AppPaths.DesignedVoiceDir, made.AudioFile);

        lib.Delete(made.Id);

        Assert.Empty(lib.Load());
        Assert.False(File.Exists(wav));
    }

    [Fact]
    public void Delete_of_unknown_id_is_a_no_op()
    {
        var lib = new DesignLibrary();
        lib.Create("keep", "d", "t", new byte[] { 1 });
        lib.Delete("does-not-exist");
        Assert.Single(lib.Load());
    }

    [Fact]
    public void Load_survives_a_corrupt_manifest()
    {
        Directory.CreateDirectory(AppPaths.DesignedVoiceDir);
        File.WriteAllText(Path.Combine(AppPaths.DesignedVoiceDir, "manifest.json"), "{ not json");
        Assert.Empty(new DesignLibrary().Load());
    }
}
