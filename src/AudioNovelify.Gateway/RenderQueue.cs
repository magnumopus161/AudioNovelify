using System.Threading.Channels;

namespace AudioNovelify.Gateway;

public sealed class RenderQueue
{
    private readonly Channel<RenderJob> _ch = Channel.CreateUnbounded<RenderJob>();

    public void Enqueue(RenderJob job) => _ch.Writer.TryWrite(job);

    public IAsyncEnumerable<RenderJob> ReadAllAsync(CancellationToken ct = default) =>
        _ch.Reader.ReadAllAsync(ct);

    public void Complete() => _ch.Writer.Complete();
}
