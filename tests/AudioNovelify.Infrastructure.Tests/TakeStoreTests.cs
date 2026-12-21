using AudioNovelify.CostStudio;
using AudioNovelify.Infrastructure.Takes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

public sealed class TakeStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly SimpleDbContextFactory _factory;

    public TakeStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "audionovelify-take-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        var dbPath = Path.Combine(_dir, "novel.db");
        var options = SqliteStorageHelper.CreateDbOptions(dbPath);
        _factory = new SimpleDbContextFactory(options);
        NovelDbInitializer.EnsureSchemaAsync(_factory).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }

            Directory.Delete(_dir, true);
        }
    }

    private const string HashA = "aaaa1111";
    private const string HashB = "bbbb2222";
    private const string VoiceFamily1 = "voice-family-1";
    private const string VoiceFamily2 = "voice-family-2";

    [Fact]
    public async Task SaveTake_persists_row_and_returns_id()
    {
        var store = new TakeStore(_factory);
        var id = await store.SaveTakeAsync(HashA, VoiceFamily1, @"C:\wavs\chunk_0001.wav");

        Assert.True(id > 0);
        var takes = await store.GetTakesForHashAsync(HashA);
        var row = takes.Single();
        Assert.Equal(HashA, row.ChunkHash);
        Assert.Equal(VoiceFamily1, row.VoiceParamsHash);
        Assert.Equal(@"C:\wavs\chunk_0001.wav", row.WavPath);
        Assert.True(row.IsActive);
    }

    [Fact]
    public async Task SaveTake_twice_with_same_path_is_noop_and_reuses_id()
    {
        var store = new TakeStore(_factory);
        var id1 = await store.SaveTakeAsync(HashA, VoiceFamily1, @"C:\wavs\same.wav");
        var id2 = await store.SaveTakeAsync(HashA, VoiceFamily1, @"C:\wavs\same.wav");

        Assert.Equal(id1, id2);
        var all = await store.GetTakesForHashAsync(HashA);
        Assert.Single(all);
        Assert.Equal(@"C:\wavs\same.wav", all[0].WavPath);
    }

    [Fact]
    public async Task GetTakesForHash_returns_newest_first_and_keeps_old_takes()
    {
        var store = new TakeStore(_factory);
        await store.SaveTakeAsync(HashA, VoiceFamily1, @"C:\wavs\v1.wav");
        await store.SaveTakeAsync(HashA, VoiceFamily1, @"C:\wavs\v2.wav");
        await store.SaveTakeAsync(HashB, VoiceFamily1, @"C:\wavs\other.wav");

        var takes = await store.GetTakesForHashAsync(HashA);

        Assert.Equal(2, takes.Count);
        Assert.Equal(@"C:\wavs\v2.wav", takes[0].WavPath);
        Assert.Equal(@"C:\wavs\v1.wav", takes[1].WavPath);
        Assert.All(takes, t => Assert.Equal(HashA, t.ChunkHash));
    }

    [Fact]
    public async Task SaveTake_deactivates_previous_active_in_same_family_only()
    {
        var store = new TakeStore(_factory);
        await store.SaveTakeAsync(HashA, VoiceFamily1, @"C:\wavs\family1-v1.wav");
        await store.SaveTakeAsync(HashA, VoiceFamily2, @"C:\wavs\family2-v1.wav");
        await store.SaveTakeAsync(HashB, VoiceFamily1, @"C:\wavs\otherhash-v1.wav");
        await store.SaveTakeAsync(HashA, VoiceFamily1, @"C:\wavs\family1-v2.wav");

        var active = await store.GetActiveTakeAsync(HashA, VoiceFamily1);
        Assert.NotNull(active);
        Assert.Equal(@"C:\wavs\family1-v2.wav", active!.WavPath);

        // Other families keep their active marker: one active take per family.
        var otherFamilyActive = await store.GetActiveTakeAsync(HashA, VoiceFamily2);
        Assert.NotNull(otherFamilyActive);
        Assert.Equal(@"C:\wavs\family2-v1.wav", otherFamilyActive!.WavPath);
        var otherHashActive = await store.GetActiveTakeAsync(HashB, VoiceFamily1);
        Assert.NotNull(otherHashActive);
    }

    [Fact]
    public async Task SetActiveTake_flips_marker_without_touching_files_or_deleting()
    {
        var store = new TakeStore(_factory);
        var wavDir = Path.Combine(_dir, "wavs");
        Directory.CreateDirectory(wavDir);
        var v1 = Path.Combine(wavDir, "v1.wav");
        var v2 = Path.Combine(wavDir, "v2.wav");
        await File.WriteAllTextAsync(v1, "old take");
        await File.WriteAllTextAsync(v2, "new take");

        await store.SaveTakeAsync(HashA, VoiceFamily1, v1);
        await store.SaveTakeAsync(HashA, VoiceFamily1, v2);

        // v2 is active (latest save). Switch back to v1.
        var all = await store.GetTakesForHashAsync(HashA);
        var v1Row = all.Single(t => t.WavPath == v1);
        var switched = await store.SetActiveTakeAsync(v1Row.Id);

        Assert.True(switched);
        var active = await store.GetActiveTakeAsync(HashA, VoiceFamily1);
        Assert.Equal(v1, active!.WavPath);

        // Nothing deleted, files untouched: the superseded take is fully intact.
        Assert.Equal(2, all.Count);
        Assert.Equal("old take", await File.ReadAllTextAsync(v1));
        Assert.Equal("new take", await File.ReadAllTextAsync(v2));
    }

    [Fact]
    public async Task SetActiveTake_returns_false_for_unknown_id()
    {
        var store = new TakeStore(_factory);
        Assert.False(await store.SetActiveTakeAsync(999_999));
    }

    [Fact]
    public async Task SetActiveTake_after_explicit_inactive_save_activates_only_target()
    {
        var store = new TakeStore(_factory);
        // Save a take without activating (e.g. background pre-render).
        await store.SaveTakeAsync(HashA, VoiceFamily1, @"C:\wavs\idle.wav", active: false);
        await store.SaveTakeAsync(HashA, VoiceFamily1, @"C:\wavs\active.wav");

        var all = await store.GetTakesForHashAsync(HashA);
        var idle = all.Single(t => t.WavPath.EndsWith("idle.wav"));
        Assert.True(await store.SetActiveTakeAsync(idle.Id));

        var active = await store.GetActiveTakeAsync(HashA, VoiceFamily1);
        Assert.EndsWith("idle.wav", active!.WavPath);
        var count = await store.GetTakesForHashAsync(HashA);
        Assert.Equal(2, count.Count(t => !t.IsActive) + count.Count(t => t.IsActive));
        Assert.Equal(1, count.Count(t => t.IsActive));
    }

    [Fact]
    public async Task ListRecent_returns_takes_across_hashes_newest_first_and_capped()
    {
        var store = new TakeStore(_factory);
        for (var i = 0; i < 5; i++)
            await store.SaveTakeAsync("hash-" + i, VoiceFamily1, $@"C:\wavs\chunk_{i}.wav");

        var recent = await store.ListRecentAsync(count: 3);
        Assert.Equal(3, recent.Count);
        Assert.Equal(@"C:\wavs\chunk_4.wav", recent[0].WavPath);
        Assert.Equal(@"C:\wavs\chunk_3.wav", recent[1].WavPath);
        Assert.Equal(@"C:\wavs\chunk_2.wav", recent[2].WavPath);

        Assert.Empty(await store.ListRecentAsync(count: 0));
    }

    [Fact]
    public async Task SaveTake_rejects_empty_hashes_and_paths()
    {
        var store = new TakeStore(_factory);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveTakeAsync("", VoiceFamily1, "x.wav"));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveTakeAsync(HashA, "", "x.wav"));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveTakeAsync(HashA, VoiceFamily1, ""));
    }

    [Fact]
    public async Task Takes_survive_a_fresh_context_and_schema_rerun()
    {
        var store = new TakeStore(_factory);
        await store.SaveTakeAsync(HashA, VoiceFamily1, @"C:\wavs\durable.wav");

        // Schema init is idempotent; re-running must not wipe takes.
        await NovelDbInitializer.EnsureSchemaAsync(_factory);
        var takes = await new TakeStore(_factory).GetTakesForHashAsync(HashA);
        Assert.Single(takes);
        Assert.Equal(@"C:\wavs\durable.wav", takes[0].WavPath);
    }
}

public sealed class TakeKeyTests
{
    private static IReadOnlyDictionary<string, string> Params() => ContentKeyParams.Of(
        ("provider", "elevenlabs"),
        ("voice", "coral"),
        ("intensity", "0.7"),
        ("seed", "42"),
        ("take_seed", "42"));

    [Fact]
    public void Identical_inputs_hash_identically_regardless_of_parameter_order()
    {
        var p1 = ContentKeyParams.Of(("a", "1"), ("b", "2"), ("c", "3"));
        var p2 = ContentKeyParams.Of(("c", "3"), ("a", "1"), ("b", "2"));

        var k1 = TakeKeyBuilder.Build("text", "SPEAKER", "neutral", p1);
        var k2 = TakeKeyBuilder.Build("text", "SPEAKER", "neutral", p2);

        Assert.Equal(k1.ChunkHash, k2.ChunkHash);
        Assert.Equal(k1.VoiceParamsHash, k2.VoiceParamsHash);
    }

    [Fact]
    public void Any_change_to_text_speaker_emotion_or_params_changes_the_chunk_hash()
    {
        var baseline = TakeKeyBuilder.Build("hello world", "ELENA", "fear", Params());

        Assert.NotEqual(baseline.ChunkHash,
            TakeKeyBuilder.Build("hello world!", "ELENA", "fear", Params()).ChunkHash);
        Assert.NotEqual(baseline.ChunkHash,
            TakeKeyBuilder.Build("hello world", "MARCUS", "fear", Params()).ChunkHash);
        Assert.NotEqual(baseline.ChunkHash,
            TakeKeyBuilder.Build("hello world", "ELENA", "anger", Params()).ChunkHash);
        Assert.NotEqual(baseline.ChunkHash,
            TakeKeyBuilder.Build("hello world", "ELENA", "fear",
                ContentKeyParams.Of(("provider", "openai"), ("voice", "coral"),
                    ("intensity", "0.7"), ("seed", "42"), ("take_seed", "42"))).ChunkHash);
    }

    [Fact]
    public void VoiceParamsHash_depends_only_on_parameters()
    {
        var k1 = TakeKeyBuilder.Build("text one", "ELENA", "fear", Params());
        var k2 = TakeKeyBuilder.Build("totally different text", "MARCUS", "anger", Params());

        // Same parameters, different content: chunk hash differs, family hash identical.
        Assert.NotEqual(k1.ChunkHash, k2.ChunkHash);
        Assert.Equal(k1.VoiceParamsHash, k2.VoiceParamsHash);
    }

    [Fact]
    public void ChunkHash_is_64_char_lowercase_hex()
    {
        var key = TakeKeyBuilder.Build("text", "SPEAKER", "neutral", Params());
        Assert.Matches("^[0-9a-f]{64}$", key.ChunkHash);
        Assert.Matches("^[0-9a-f]{64}$", key.VoiceParamsHash);
    }
}