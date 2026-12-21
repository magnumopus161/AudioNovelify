using System.Threading.Channels;

namespace AudioNovelify.Gateway;

public sealed class RenderQueue
{
    private readonly Channel<RenderJob> _ch = Channel.CreateUnbounded<RenderJob>();

    public void Enqueue(RenderJob job)
    {
        // TryWrite only fails once the channel is completed; silently discarding
        // jobs would drop render work without any signal.
        if (!_ch.Writer.TryWrite(job))
            throw new InvalidOperationException(
                "Render queue is complete; cannot enqueue job '" + $"{string.Join(",", job.ChunkIds)}" + "'.");
    }

    public IAsyncEnumerable<RenderJob> ReadAllAsync(CancellationToken ct = default) =>
        _ch.Reader.ReadAllAsync(ct);

    public void Complete() => _ch.Writer.Complete();
}
