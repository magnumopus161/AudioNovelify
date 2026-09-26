using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Gateway;

public sealed class BatchRenderer(TtsGateway tts, IDbContextFactory<NovelDbContext> dbFactory)
{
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

    public async Task RenderPendingAsync(RenderJob job, IRenderProgress progress, int maxWorkers = 4, CancellationToken ct = default)
    {
        Directory.CreateDirectory(AppPaths.WavDir);

        List<ScriptRow> snapshot;
        await using (var read = await dbFactory.CreateDbContextAsync(ct))
            snapshot = await read.ScriptRows
                .Where(r => job.ChunkIds.Contains(r.Id))
                .ToListAsync(ct);

        var byLength = snapshot.OrderBy(r => r.Text.Length).ToList();
        var order = byLength.Select(r => r.Id).ToArray();
        var lens = byLength.Select(r => r.Text.Length).ToArray();

        var done = 0;
        using var gate = new SemaphoreSlim(maxWorkers);
        var tasks = new List<Task>();

        foreach (var group in SubBatch(lens, minSize: 4, ratio: 5.0))
        {
            foreach (var pos in group)
            {
                if (ct.IsCancellationRequested) break;
                var src = byLength[pos];
                var id = src.Id;

                bool acquired;
                try { await gate.WaitAsync(ct); acquired = true; }
                catch (OperationCanceledException) { break; }
                if (!acquired) break;

                // ct is deliberately not passed to Task.Run: a task cancelled
                // before it starts would never run its finally, leaking the gate.
                tasks.Add(Task.Run(async () =>
                {
                    string status;
                    try
                    {
                        await MarkAsync(id, "generating");
                        var wav = await tts.SpeakAsync(
                            new Core.ScriptChunk(id, src.Speaker, src.Text, src.Emotion,
                                src.Intensity, src.Instruct, "generating", src.PauseAfterMs),
                            job.Options, ct);
                        await File.WriteAllBytesAsync(
                            Path.Combine(AppPaths.WavDir, $"chunk_{id:D4}.wav"), wav, ct);
                        status = "done";
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        status = "pending";
                    }
                    catch (Exception)
                    {
                        status = "error";
                    }

                    try { await MarkAsync(id, status); }
                    finally { gate.Release(); }

                    progress.Report(id, status, Interlocked.Increment(ref done), snapshot.Count);
                }));
            }
        }
        await Task.WhenAll(tasks);
    }

    private async Task MarkAsync(int id, string status)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var row = await db.ScriptRows.FirstOrDefaultAsync(r => r.Id == id);
        if (row is null) return;
        row.Status = status;
        await db.SaveChangesAsync();
    }
}
