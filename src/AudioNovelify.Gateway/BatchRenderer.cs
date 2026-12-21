using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Gateway;

public sealed class BatchRenderer
{
    private readonly TtsGateway _tts;
    private readonly IDbContextFactory<NovelDbContext>? _dbFactory;
    private readonly NovelDbContext? _sharedDb;
    private readonly SemaphoreSlim _sharedDbLock = new(1, 1);
    private readonly string _defaultWavDir;
    private Func<IRenderProgress, int, string, int, int, Task>? _reportOverride;

    /// <summary>
    /// Test seam replacing the progress-report call; the renderer awaits its returned task.
    /// </summary>
    internal void SetReportOverride(Func<IRenderProgress, int, string, int, int, Task> report)
    {
        _reportOverride = report;
    }

    public BatchRenderer(TtsGateway tts, IDbContextFactory<NovelDbContext> dbFactory, string defaultWavDir)
    {
        _tts = tts;
        _dbFactory = dbFactory;
        _defaultWavDir = defaultWavDir;
    }

    public BatchRenderer(TtsGateway tts, NovelDbContext db, string defaultWavDir)
    {
        _tts = tts;
        _sharedDb = db;
        _defaultWavDir = defaultWavDir;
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

        var ordered = rows.OrderBy(r => r.Text.Length).ToList();
        var lens = ordered.Select(r => r.Text.Length).ToArray();
        var voiceResolver = new CharacterVoiceResolverInstance(profiles, job.Options.Voice);
        var done = 0;
        var total = ordered.Count;
        using var gate = new SemaphoreSlim(Math.Max(1, maxWorkers));
        var tasks = new List<Task>(ordered.Count);

        foreach (var group in SubBatch(lens, minSize: 4, ratio: 5.0))
        {
            foreach (var pos in group)
            {
                var item = ordered[pos];
                await gate.WaitAsync(ct);
                tasks.Add(Task.Run(async () =>
                {
                    var finalStatus = "error";
                    try
                    {
                        await UpdateStatusAsync(item.Id, "generating", ct);
                        var resolved = voiceResolver.Resolve(item.Speaker);
                        var chunkOptions = job.Options with
                        {
                            Voice = resolved.Voice,
                            ReferenceWavPath = resolved.ReferenceWavPath,
                        };
                        var wav = await _tts.SpeakAsync(
                            new ScriptChunk(
                                item.Id,
                                item.Speaker,
                                item.Text,
                                item.Emotion,
                                item.Intensity,
                                item.Instruct,
                                "generating",
                                item.PauseAfterMs),
                            chunkOptions,
                            ct);
                        await File.WriteAllBytesAsync(
                            Path.Combine(targetWavDir, $"chunk_{item.Id:D4}.wav"),
                            wav,
                            ct);
                        finalStatus = "done";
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
                        var currentDone = Interlocked.Increment(ref done);
                        // Release the gate exactly once, even if progress reporting throws,
                        // so Task.WhenAll cannot deadlock on a leaked semaphore.
                        try
                        {
                            if (_reportOverride is not null)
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
        }

        await Task.WhenAll(tasks);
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
                r.Status))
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
                    row.Status = status;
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
                row.Status = status;
                await _sharedDb.SaveChangesAsync(ct);
            }
        }
        finally
        {
            _sharedDbLock.Release();
        }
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
        string Status);
}
