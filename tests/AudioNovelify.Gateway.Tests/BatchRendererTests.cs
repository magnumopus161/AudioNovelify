using AudioNovelify.Core;
using AudioNovelify.CostStudio;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class BatchRendererTests
{
    private sealed class RecordingTtsHandler : HttpMessageHandler
    {
        private readonly byte[] _responseBytes;

        public RecordingTtsHandler(byte[]? responseBytes = null)
        {
            _responseBytes = responseBytes ?? new byte[] { 82, 73, 70, 70 };
        }

        public ConcurrentBag<(string Text, string Voice, string? ReferenceWav)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var text = root.GetProperty("text").GetString() ?? "";
            var voice = root.GetProperty("voice").GetString() ?? "";
            var refWav = root.TryGetProperty("reference_wav", out var rw) && rw.ValueKind != JsonValueKind.Null
                ? rw.GetString()
                : null;
            Requests.Add((text, voice, refWav));

            var res = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_responseBytes)
            };
            res.Content.Headers.ContentType = new("audio/wav");
            return res;
        }
    }

    private sealed class ProgressSpy : IRenderProgress
    {
        public ConcurrentBag<(int ChunkId, string Status, int Done, int Total)> Reports { get; } = new();

        public void Report(int chunkId, string status, int done, int total) =>
            Reports.Add((chunkId, status, done, total));
    }

    [Fact]
    public async Task RenderPendingAsync_sends_pronunciations_to_tts_and_keeps_row_text()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "audionovelify-pron-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var options = new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite($"Data Source={Path.Combine(tempDir, "novel.db")};Pooling=False")
                .Options;
            var factory = new SimpleDbContextFactory(options);
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Book", "");
            var rows = await store.ReplaceScriptAsync(project.Id,
                [new ScriptChunk(0, "NARRATOR", "Siobhan left.", "neutral", 0.5, "", "pending")]);

            var dictionaries = new PronunciationDictionaryStore(Path.Combine(tempDir, "pronunciation"));
            dictionaries.SaveProject(project.Id,
                new PronunciationDictionary([new PronunciationEntry("Siobhan", "shiv-AWN")]));

            var handler = new RecordingTtsHandler();
            var renderer = new BatchRenderer(
                new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200"), factory, tempDir)
            {
                Pronunciations = dictionaries,
            };
            await renderer.RenderPendingAsync(
                new RenderJob(rows.Select(r => r.Id).ToList(),
                    new TtsOptions("local", "auto", "English", "v", null), ProjectId: project.Id),
                new ProgressSpy());

            Assert.Equal("shiv-AWN left.", Assert.Single(handler.Requests).Text);
            Assert.Equal("Siobhan left.", Assert.Single(await store.GetScriptRowsAsync(project.Id)).Text);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SubBatch_sorts_by_length_and_respects_min_size()
    {
        var lens = new[] { 100, 5, 50, 7 };
        var groups = BatchRenderer.SubBatch(lens, minSize: 2, ratio: 5.0);
        Assert.Equal(2, groups.Count);
        Assert.Equal(new[] { 1, 3 }, groups[0]);
    }

    [Fact]
    public async Task RenderPendingAsync_uses_per_character_voice_alias_and_project_wav_dir_concurrently()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "audionovelify-batch-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "novel.db");
        var projectWavDir = Path.Combine(tempDir, "project_1", "wav");
        var defaultWavDir = Path.Combine(tempDir, "default_wav");

        try
        {
            var options = new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;
            var factory = new SimpleDbContextFactory(options);
            await NovelDbInitializer.EnsureSchemaAsync(factory);

            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Chapter 1", "");
            await store.UpsertCharacterAsync(project.Id, "ELENA", "Bella", "", "", "", @"C:\refs\elena.wav");
            await store.UpsertCharacterAsync(project.Id, "YOUNG ELENA", "", "ELENA", "", "", "");
            await store.UpsertCharacterAsync(project.Id, "MARCUS", "Orion", "", "", "", "");

            var inserted = await store.ReplaceScriptAsync(project.Id, new[]
            {
                new ScriptChunk(0, "ELENA", "Line one.", "neutral", 0.5, "Calm.", "pending"),
                new ScriptChunk(1, "YOUNG ELENA", "Line two.", "hope", 0.6, "Light.", "pending"),
                new ScriptChunk(2, "MARCUS", "Line three.", "angry", 0.8, "Sharp.", "pending"),
                new ScriptChunk(3, "UNKNOWN", "Line four.", "neutral", 0.2, "Quiet.", "pending"),
            });

            var handler = new RecordingTtsHandler();
            var tts = new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200");
            var renderer = new BatchRenderer(tts, factory, defaultWavDir);
            var progress = new ProgressSpy();

            var job = new RenderJob(
                inserted.Select(r => r.Id).ToList(),
                new TtsOptions("local", "auto", "English", "DefaultRyan", null),
                ProjectId: project.Id,
                WavDir: projectWavDir);

            await renderer.RenderPendingAsync(job, progress, maxWorkers: 4);

            var updatedRows = await store.GetScriptRowsAsync(project.Id);
            Assert.All(updatedRows, r => Assert.Equal("done", r.Status));
            Assert.All(updatedRows, r => Assert.True(File.Exists(Path.Combine(projectWavDir, $"chunk_{r.Id:D4}.wav"))));
            Assert.False(Directory.Exists(defaultWavDir));
            Assert.Equal(4, progress.Reports.Count);

            Assert.Contains(handler.Requests, r => r.Text == "Line one." && r.Voice == "Bella" && r.ReferenceWav == @"C:\refs\elena.wav");
            Assert.Contains(handler.Requests, r => r.Text == "Line two." && r.Voice == "Bella" && r.ReferenceWav == @"C:\refs\elena.wav");
            Assert.Contains(handler.Requests, r => r.Text == "Line three." && r.Voice == "Orion" && r.ReferenceWav is null);
            Assert.Contains(handler.Requests, r => r.Text == "Line four." && r.Voice == "DefaultRyan" && r.ReferenceWav is null);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    private sealed class ThrowingProgress : IRenderProgress
    {
        public void Report(int chunkId, string status, int done, int total) =>
            throw new InvalidOperationException("boom");
    }

    [Fact]
    public async Task RenderPendingAsync_throwing_progress_report_does_not_deadlock()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "audionovelify-batch-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "novel.db");
        var wavDir = Path.Combine(tempDir, "wav");

        try
        {
            var options = new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;
            var factory = new SimpleDbContextFactory(options);
            await NovelDbInitializer.EnsureSchemaAsync(factory);

            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Chapter 1", "");
            var inserted = await store.ReplaceScriptAsync(project.Id, new[]
            {
                new ScriptChunk(0, "ELENA", "Line one.", "neutral", 0.5, "", "pending"),
                new ScriptChunk(1, "MARCUS", "Line two.", "neutral", 0.5, "", "pending"),
                new ScriptChunk(2, "ELENA", "Line three.", "neutral", 0.5, "", "pending"),
            });

            var handler = new RecordingTtsHandler();
            var tts = new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200");
            var renderer = new BatchRenderer(tts, factory, wavDir);
            var job = new RenderJob(
                inserted.Select(r => r.Id).ToList(),
                new TtsOptions("local", "auto", "English", "DefaultRyan", null),
                ProjectId: project.Id,
                WavDir: wavDir);

            // maxWorkers 1 so a leaked semaphore would block subsequent chunks forever.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await renderer.RenderPendingAsync(job, new ThrowingProgress(), maxWorkers: 1, ct: cts.Token);

            Assert.Equal(3, handler.Requests.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task RenderPendingAsync_skips_done_chunks_unless_forced()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "audionovelify-batch-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "novel.db");
        var wavDir = Path.Combine(tempDir, "wav");

        try
        {
            var options = new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;
            var factory = new SimpleDbContextFactory(options);
            await NovelDbInitializer.EnsureSchemaAsync(factory);

            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Chapter 1", "");
            var inserted = await store.ReplaceScriptAsync(project.Id, new[]
            {
                new ScriptChunk(0, "ELENA", "Line one.", "neutral", 0.5, "", "pending"),
                new ScriptChunk(1, "MARCUS", "Line two.", "neutral", 0.5, "", "pending"),
                new ScriptChunk(2, "ELENA", "Line three.", "neutral", 0.5, "", "pending"),
            });

            // Mark one chunk as already rendered before the run.
            using (var db = new NovelDbContext(new DbContextOptionsBuilder<NovelDbContext>()
                       .UseSqlite($"Data Source={dbPath}")
                       .Options))
            {
                var row = await db.ScriptRows.FirstAsync(r => r.Id == inserted[0].Id);
                row.Status = "done";
                await db.SaveChangesAsync();
            }

            var handler = new RecordingTtsHandler();
            var tts = new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200");
            var renderer = new BatchRenderer(tts, factory, wavDir);
            var progress = new ProgressSpy();
            var job = new RenderJob(
                inserted.Select(r => r.Id).ToList(),
                new TtsOptions("local", "auto", "English", "DefaultRyan", null),
                ProjectId: project.Id,
                WavDir: wavDir);

            await renderer.RenderPendingAsync(job, progress, maxWorkers: 4);
            Assert.Equal(2, handler.Requests.Count);

            // Forced re-render ignores the done status and re-renders all three.
            var forced = new RecordingTtsHandler();
            var renderer2 = new BatchRenderer(new TtsGateway(new HttpClient(forced), "http://127.0.0.1:4200"), factory, wavDir);
            await renderer2.RenderPendingAsync(job, new ProgressSpy(), maxWorkers: 4, force: true);
            Assert.Equal(3, forced.Requests.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task RenderPendingAsync_blob_cache_hit_skips_tts_and_miss_stores_chunk_wav()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "audionovelify-batch-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "novel.db");
        var wavDir = Path.Combine(tempDir, "wav");
        var cacheRoot = Path.Combine(tempDir, "cache");

        try
        {
            var options = new DbContextOptionsBuilder<NovelDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;
            var factory = new SimpleDbContextFactory(options);
            await NovelDbInitializer.EnsureSchemaAsync(factory);

            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Chapter 1", "");
            var inserted = await store.ReplaceScriptAsync(project.Id, new[]
            {
                new ScriptChunk(0, "ELENA", "Line one.", "neutral", 0.5, "", "pending"),
                new ScriptChunk(1, "MARCUS", "Line two.", "neutral", 0.5, "", "pending"),
            });

            // Pre-seed the cache for chunk 0 with bytes distinct from what the
            // sidecar stub returns, so the test can prove the hit is reused verbatim.
            var cache = new BlobCache(cacheRoot);
            var cachedBytes = new byte[] { 9, 9, 9, 9 };
            var sidecarBytes = new byte[] { 82, 73, 70, 70 };
            var seedHint = EmotionProsodyMapper.ComputeSeedHint("Line one.", "ELENA", "neutral", 0.5);
            var preHitKey = BatchRenderer.ComputeChunkContentKey(
                "Line one.", "ELENA", "neutral",
                new TtsOptions("local", "auto", "", "DefaultRyan", null), 0.5, seedHint);
            cache.Set(BlobCacheCategory.Tts, preHitKey, cachedBytes);

            var handler = new RecordingTtsHandler(sidecarBytes);
            var tts = new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200");
            var renderer = new BatchRenderer(tts, factory, wavDir, cache);
            var job = new RenderJob(
                inserted.Select(r => r.Id).ToList(),
                new TtsOptions("local", "auto", "", "DefaultRyan", null),
                ProjectId: project.Id,
                WavDir: wavDir);

            await renderer.RenderPendingAsync(job, new ProgressSpy(), maxWorkers: 4);

            // Only the cache-miss chunk hit the TTS endpoint.
            var request = Assert.Single(handler.Requests);
            Assert.Equal("Line two.", request.Text);

            // Cache hit: stored bytes written to disk verbatim, no TTS call.
            Assert.Equal(cachedBytes, await File.ReadAllBytesAsync(Path.Combine(wavDir, $"chunk_{inserted[0].Id:D4}.wav")));
            // Cache miss: rendered wav stored under the content key for the next run.
            Assert.True(cache.Exists(BlobCacheCategory.Tts, preHitKey));
            // The miss key must use chunk 1's own derived seed, not chunk 0's.
            var missKey = BatchRenderer.ComputeChunkContentKey(
                "Line two.", "MARCUS", "neutral",
                new TtsOptions("local", "auto", "", "DefaultRyan", null), 0.5,
                EmotionProsodyMapper.ComputeSeedHint("Line two.", "MARCUS", "neutral", 0.5));
            Assert.True(cache.Exists(BlobCacheCategory.Tts, missKey));
            Assert.Equal(sidecarBytes, await File.ReadAllBytesAsync(Path.Combine(wavDir, $"chunk_{inserted[1].Id:D4}.wav")));

            // Second run with identical parameters: both chunks are cache hits,
            // zero TTS calls, and the chunks still finish 'done'.
            var handler2 = new RecordingTtsHandler(sidecarBytes);
            var renderer2 = new BatchRenderer(
                new TtsGateway(new HttpClient(handler2), "http://127.0.0.1:4200"),
                factory, wavDir, cache);
            await renderer2.RenderPendingAsync(job, new ProgressSpy(), maxWorkers: 4);
            Assert.Empty(handler2.Requests);
            var updatedRows = await store.GetScriptRowsAsync(project.Id);
            Assert.All(updatedRows, r => Assert.Equal("done", r.Status));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }
}
