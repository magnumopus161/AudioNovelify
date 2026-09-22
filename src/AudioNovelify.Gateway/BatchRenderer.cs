using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Gateway;

public sealed class BatchRenderer(TtsGateway tts, NovelDbContext db, string wavDir)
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
        var rows = await db.ScriptRows.Where(r => job.ChunkIds.Contains(r.Id)).ToListAsync(ct);
        var order = rows.OrderBy(r => r.Text.Length).Select(r => r.Id).ToArray();
        var lens = rows.OrderBy(r => r.Text.Length).Select(r => r.Text.Length).ToArray();
        var done = 0;
        using var gate = new SemaphoreSlim(maxWorkers);
        var tasks = new List<Task>();
        foreach (var group in SubBatch(lens, minSize: 4, ratio: 5.0))
        {
            foreach (var pos in group)
            {
                var row = rows.First(r => r.Id == order[pos]);
                await gate.WaitAsync(ct);
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        row.Status = "generating";
                        await db.SaveChangesAsync(ct);
                        var wav = await tts.SpeakAsync(
                            new Core.ScriptChunk(row.Id, row.Speaker, row.Text, row.Emotion, row.Intensity, row.Instruct, row.Status, row.PauseAfterMs),
                            job.Options, ct);
                        await File.WriteAllBytesAsync(Path.Combine(wavDir, $"chunk_{row.Id:D4}.wav"), wav, ct);
                        row.Status = "done";
                    }
                    catch
                    {
                        row.Status = "error";
                    }
                    await db.SaveChangesAsync(ct);
                    Interlocked.Increment(ref done);
                    progress.Report(row.Id, row.Status, done, rows.Count);
                    gate.Release();
                }, ct));
            }
        }
        await Task.WhenAll(tasks);
    }
}
