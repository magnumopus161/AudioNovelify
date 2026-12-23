using System.Threading.Channels;

namespace AudioNovelify.Gateway;

public sealed class RenderQueue
{
    private readonly Channel<RenderJob> _ch = Channel.CreateUnbounded<RenderJob>();
    private readonly object _sync = new();
    // Queued or running jobs, each with its own cancel source.
    private readonly List<(RenderJob Job, CancellationTokenSource Cancel)> _active = [];

    /// <summary>Raised when a job is enqueued or finishes (on the caller's thread).</summary>
    public event Action? ActivityChanged;

    public void Enqueue(RenderJob job)
    {
        var entry = (job, CancellationTokenSource.CreateLinkedTokenSource(job.Cancellation));
        lock (_sync)
            _active.Add(entry);

        // TryWrite only fails once the channel is completed; silently discarding
        // jobs would drop render work without any signal.
        if (!_ch.Writer.TryWrite(job))
        {
            lock (_sync)
                _active.Remove(entry);
            throw new InvalidOperationException(
                "Render queue is complete; cannot enqueue job '" + $"{string.Join(",", job.ChunkIds)}" + "'.");
        }

        ActivityChanged?.Invoke();
    }

    public IAsyncEnumerable<RenderJob> ReadAllAsync(CancellationToken ct = default) =>
        _ch.Reader.ReadAllAsync(ct);

    /// <summary>Whether a job for this project is queued or still rendering.</summary>
    public bool IsActive(int projectId)
    {
        lock (_sync)
            return _active.Any(e => e.Job.ProjectId == projectId);
    }

    /// <summary>
    /// Cancels every queued or running job of a project. Jobs enqueued afterwards
    /// are unaffected, so rendering can be resumed right away.
    /// </summary>
    public void Cancel(int projectId)
    {
        lock (_sync)
        {
            foreach (var (job, cancel) in _active)
            {
                if (job.ProjectId == projectId)
                    cancel.Cancel();
            }
        }
    }

    /// <summary>
    /// Renders queued jobs one at a time until the queue completes or
    /// <paramref name="ct"/> is cancelled. Settles each job's
    /// <see cref="RenderJob.Completion"/>; a failing job does not stop the loop.
    /// </summary>
    public async Task ProcessAsync(
        BatchRenderer renderer,
        IRenderProgress progress,
        Func<Exception, Task>? onJobFailed = null,
        CancellationToken ct = default)
    {
        await foreach (var job in ReadAllAsync(ct))
        {
            CancellationToken jobToken;
            lock (_sync)
                jobToken = _active.First(e => ReferenceEquals(e.Job, job)).Cancel.Token;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, jobToken);
            try
            {
                await renderer.RenderPendingAsync(job, progress, ct: linked.Token);
                job.Completion?.TrySetResult(true);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                job.Completion?.TrySetCanceled(linked.Token);
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                job.Completion?.TrySetException(ex);
                if (onJobFailed is not null)
                    await onJobFailed(ex);
            }
            finally
            {
                Finish(job);
            }
        }
    }

    private void Finish(RenderJob job)
    {
        lock (_sync)
        {
            var index = _active.FindIndex(e => ReferenceEquals(e.Job, job));
            if (index >= 0)
            {
                _active[index].Cancel.Dispose();
                _active.RemoveAt(index);
            }
        }

        ActivityChanged?.Invoke();
    }

    public void Complete() => _ch.Writer.Complete();
}
