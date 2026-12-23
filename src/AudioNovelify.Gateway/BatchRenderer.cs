using AudioNovelify.Core;
using AudioNovelify.CostStudio;
using AudioNovelify.Infrastructure;
using AudioNovelify.RenderWatchdog;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Gateway;

public sealed class BatchRenderer
{
    private readonly TtsGateway _tts;
    private readonly IDbContextFactory<NovelDbContext>? _dbFactory;
    private readonly NovelDbContext? _sharedDb;
    private readonly SemaphoreSlim _sharedDbLock = new(1, 1);
    private readonly string _defaultWavDir;
    private readonly BlobCache? _blobCache;
    private Func<IRenderProgress, int, string, int, int, Task>? _reportOverride;

    /// <summary>
    /// Series/project pronunciation dictionaries applied to the text sent to TTS.
    /// The stored script row keeps its original text.
    /// </summary>
    public PronunciationDictionaryStore? Pronunciations { get; init; }

    /// <summary>
    /// Test seam replacing the progress-report call; the renderer awaits its returned task.
    /// </summary>
    internal void SetReportOverride(Func<IRenderProgress, int, string, int, int, Task> report)
    {
        _reportOverride = report;
    }

    /// <summary>
    /// Time budget for one chunk's synthesis (retries included), by text length.
    /// A chunk that overruns it is abandoned and marked 'error'. Internal for tests.
    /// </summary>
    internal Func<int, TimeSpan> ChunkTimeout { get; set; } = RenderWatchdogThreshold.Compute;

    public BatchRenderer(TtsGateway tts, IDbContextFactory<NovelDbContext> dbFactory, string defaultWavDir)
        : this(tts, dbFactory, defaultWavDir, blobCache: null)
    {
    }

    public BatchRenderer(TtsGateway tts, IDbContextFactory<NovelDbContext> dbFactory, string defaultWavDir, BlobCache? blobCache)
    {
        _tts = tts;
        _dbFactory = dbFactory;
        _defaultWavDir = defaultWavDir;
        _blobCache = blobCache;
    }

    public BatchRenderer(TtsGateway tts, NovelDbContext db, string defaultWavDir)
        : this(tts, db, defaultWavDir, blobCache: null)
    {
    }

    public BatchRenderer(TtsGateway tts, NovelDbContext db, string defaultWavDir, BlobCache? blobCache)
    {
        _tts = tts;
        _sharedDb = db;
        _defaultWavDir = defaultWavDir;
        _blobCache = blobCache;
    }

    /// <summary>
    /// Deterministic content key for one chunk render (CostStudio contract hash over
    /// text + resolved voice + emotion + render params). Identical parameters hash to
    /// the same key, so cache hits skip the TTS call and the derived per-chunk seed
    /// stays stable across re-renders.
    /// </summary>
    internal static string ComputeChunkContentKey(
        string text,
        string speaker,
        string emotion,
        TtsOptions options,
        double intensity,
        int seedHint)
    {
        var parameters = ContentKeyParams.Of(
            ("provider", options.Mode),
            ("voice", options.Voice),
            ("intensity", intensity.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
            ("seed", seedHint.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("take_seed", (options.TakeSeed ?? seedHint).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return ContentKeyHasher.ComputeHash(new ContentKeySpec(text, speaker, emotion, parameters));
    }

    public static IReadOnlyList<IReadOnlyList<int>> SubBatch(int[] lens, int minSize, double ratio)
    {
        var order = lens.Select((len, idx) => (len, idx)).OrderBy(p => p.len).ToList();
        var groups = new List<IReadOnlyList<int>>();
        var cur = new List<int>();
        foreach (var (len, idx) in order)
        {
            if (cur.Count >= minSize)
            {
                var curMin = cur.Select(i => lens[i]).Min();
                if ((double)len / Math.Max(1, curMin) >= ratio)
                {
                    groups.Add(cur.ToList());
                    cur.Clear();
                }
            }
            cur.Add(idx);
        }
        if (cur.Count > 0)
            groups.Add(cur);
        return groups;
    }

    public async Task RenderPendingAsync(
        RenderJob job,
        IRenderProgress progress,
        int maxWorkers = 4,
        CancellationToken ct = default,
        bool force = false)
    {
        if (job.ChunkIds.Count == 0)
            return;

        var targetWavDir = string.IsNullOrWhiteSpace(job.WavDir) ? _defaultWavDir : job.WavDir;
        Directory.CreateDirectory(targetWavDir);

        var (rows, profiles) = await LoadJobDataAsync(job, ct);
        if (!force)
        {
            // Chunks already rendered 'done' keep their wav on disk; re-rendering them
            // on restart would burn TTS spend for no new output.
            rows = rows.Where(r => r.Status != "done").ToList();
        }
        if (rows.Count == 0)
            return;

        var projectId = job.ProjectId ?? rows[0].ProjectId;
        var pronunciation = Pronunciations?.LoadEffective(projectId, await LoadSeriesIdAsync(projectId, ct));

        var ordered = rows.OrderBy(r => r.Text.Length).ToList();
        var lens = ordered.Select(r => r.Text.Length).ToArray();
        var voiceResolver = new CharacterVoiceResolverInstance(profiles, job.Options.Voice);
        var done = 0;
        var total = ordered.Count;
        using var gate = new SemaphoreSlim(Math.Max(1, maxWorkers));
        var tasks = new List<Task>(ordered.Count);

        foreach (var pos in SubBatch(lens, minSize: 4, ratio: 5.0).SelectMany(g => g))
        {
            var item = ordered[pos];
            try
            {
                await gate.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break; // Stop claiming; chunks already in flight are awaited below.
            }

            tasks.Add(Task.Run(async () =>
            {
                var finalStatus = "error";
                var cancelled = false;
                try
                {
                    await UpdateStatusAsync(item.Id, "generating", ct);
                    var resolved = voiceResolver.Resolve(item.Speaker);
                    var chunkOptions = job.Options with
                    {
                        Voice = resolved.Voice,
                        ReferenceWavPath = resolved.ReferenceWavPath,
                        Language = string.IsNullOrWhiteSpace(item.Lang) ? job.Options.Language : item.Lang,
                    };
                    var chunk = new ScriptChunk(
                        item.Id,
                        item.Speaker,
                        item.Text,
                        item.Emotion,
                        item.Intensity,
                        item.Instruct,
                        "generating",
                        item.PauseAfterMs);

                    // Deterministic per-chunk seed: an explicit TakeSeed wins,
                    // otherwise the seed is derived from the chunk content so a
                    // re-render with identical parameters reproduces the same take.
                    var seedHint = chunkOptions.TakeSeed
                        ?? EmotionProsodyMapper.ComputeSeedHint(
                            chunk.Text, chunk.Speaker, chunk.Emotion, chunk.Intensity);

                    // After the seed, so editing the dictionary does not reshuffle takes.
                    chunk = PronunciationHints.ApplyToChunk(chunk, pronunciation);

                    byte[] wav;
                    var cacheKey = ComputeChunkContentKey(
                        chunk.Text, chunk.Speaker, chunk.Emotion, chunkOptions, chunk.Intensity, seedHint);
                    if (_blobCache is not null && _blobCache.TryGet(BlobCacheCategory.Tts, cacheKey, out var cachedWav))
                    {
                        // Cache hit: reuse the stored take, skip the TTS call entirely.
                        wav = cachedWav;
                    }
                    else
                    {
                        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        budget.CancelAfter(ChunkTimeout(chunk.Text.Length));
                        wav = await _tts.SpeakAsync(chunk, chunkOptions with { TakeSeed = seedHint }, budget.Token);
                        if (_blobCache is not null && wav.Length > 0)
                            _blobCache.Set(BlobCacheCategory.Tts, cacheKey, wav);
                    }

                    // Not cancellable: the audio is already paid for, and a cancel
                    // mid-write would leave a truncated wav behind.
                    await File.WriteAllBytesAsync(
                        Path.Combine(targetWavDir, $"chunk_{item.Id:D4}.wav"),
                        wav,
                        CancellationToken.None);
                    finalStatus = "done";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Cancel is not a failure: put the row back the way it was so
                    // the next render picks it up.
                    cancelled = true;
                    finalStatus = item.Status == "generating" ? "pending" : item.Status;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning($"TTS synthesis failed for chunk {item.Id}: {ex.Message}");
                    finalStatus = "error";
                }
                finally
                {
                    try
                    {
                        await UpdateStatusAsync(item.Id, finalStatus, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Trace.TraceWarning($"Failed to persist status '{finalStatus}' for chunk {item.Id}: {ex.Message}");
                    }
                    var currentDone = cancelled ? 0 : Interlocked.Increment(ref done);
                    // Release the gate exactly once, even if progress reporting throws,
                    // so Task.WhenAll cannot deadlock on a leaked semaphore.
                    try
                    {
                        if (cancelled)
                        {
                            // A cancelled chunk did not progress; nothing to report.
                        }
                        else if (_reportOverride is not null)
                            await _reportOverride(progress, item.Id, finalStatus, currentDone, total);
                        else
                            progress.Report(item.Id, finalStatus, currentDone, total);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Trace.TraceWarning($"Progress report failed for chunk {item.Id}: {ex.Message}");
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
            }, CancellationToken.None));
        }

        await Task.WhenAll(tasks);
        ct.ThrowIfCancellationRequested();
    }

    private async Task<int?> LoadSeriesIdAsync(int? projectId, CancellationToken ct)
    {
        if (Pronunciations is null || projectId is not int pid)
            return null;

        if (_dbFactory is not null)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            return await db.Projects.Where(p => p.Id == pid).Select(p => p.SeriesId).FirstOrDefaultAsync(ct);
        }

        await _sharedDbLock.WaitAsync(ct);
        try
        {
            return await _sharedDb!.Projects.Where(p => p.Id == pid).Select(p => p.SeriesId).FirstOrDefaultAsync(ct);
        }
        finally
        {
            _sharedDbLock.Release();
        }
    }

    private async Task<(List<ChunkSnapshot> Rows, IReadOnlyList<CharacterVoiceProfile> Profiles)> LoadJobDataAsync(
        RenderJob job,
        CancellationToken ct)
    {
        if (_dbFactory is not null)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            return await ReadFromDbAsync(db, job, ct);
        }

        await _sharedDbLock.WaitAsync(ct);
        try
        {
            return await ReadFromDbAsync(_sharedDb!, job, ct);
        }
        finally
        {
            _sharedDbLock.Release();
        }
    }

    private static async Task<(List<ChunkSnapshot> Rows, IReadOnlyList<CharacterVoiceProfile> Profiles)> ReadFromDbAsync(
        NovelDbContext db,
        RenderJob job,
        CancellationToken ct)
    {
        var chunkIds = job.ChunkIds.ToList();
        var rows = await db.ScriptRows
            .AsNoTracking()
            .Where(r => chunkIds.Contains(r.Id))
            .Select(r => new ChunkSnapshot(
                r.Id,
                r.Speaker,
                r.Text,
                r.Emotion,
                r.Intensity,
                r.Instruct,
                r.PauseAfterMs,
                r.ProjectId,
                r.Status,
                r.Lang))
            .ToListAsync(ct);

        IReadOnlyList<CharacterVoiceProfile> profiles;
        if (job.Characters is not null)
        {
            profiles = job.Characters;
        }
        else if (job.ProjectId is int pid)
        {
            profiles = await db.Characters
                .AsNoTracking()
                .Where(c => c.ProjectId == pid)
                .Select(c => new CharacterVoiceProfile(c.Name, c.Voice, c.AliasOf, c.ReferenceWavPath))
                .ToListAsync(ct);
        }
        else
        {
            profiles = Array.Empty<CharacterVoiceProfile>();
        }

        return (rows, profiles);
    }

    private async Task UpdateStatusAsync(int chunkId, string status, CancellationToken ct)
    {
        if (_dbFactory is not null)
        {
            await SqliteStorageHelper.ExecuteWriteAsync(_dbFactory, async db =>
            {
                var row = await db.ScriptRows.FirstOrDefaultAsync(r => r.Id == chunkId, ct);
                if (row is not null)
                {
                    SetStatus(row, status);
                    await db.SaveChangesAsync(ct);
                }
            }, ct);
            return;
        }

        await _sharedDbLock.WaitAsync(ct);
        try
        {
            var row = await _sharedDb!.ScriptRows.FirstOrDefaultAsync(r => r.Id == chunkId, ct);
            if (row is not null)
            {
                SetStatus(row, status);
                await _sharedDb.SaveChangesAsync(ct);
            }
        }
        finally
        {
            _sharedDbLock.Release();
        }
    }

    // The 'generating' lease timestamp is what the render watchdog measures.
    private static void SetStatus(ScriptRow row, string status)
    {
        row.Status = status;
        row.StartedAtUtc = status == "generating" ? DateTime.UtcNow : null;
    }

    private sealed record ChunkSnapshot(
        int Id,
        string Speaker,
        string Text,
        string Emotion,
        double Intensity,
        string Instruct,
        int? PauseAfterMs,
        int? ProjectId,
        string Status,
        string? Lang);
}
