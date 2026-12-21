using AudioNovelify.Core;
using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class RenderQueueTests
{
    [Fact]
    public async Task Enqueue_after_complete_throws_instead_of_silently_dropping()
    {
        var queue = new RenderQueue();
        var job = new RenderJob(
            new[] { 0 },
            new TtsOptions("local", "auto", "English", "DefaultRyan", null));

        queue.Enqueue(job);
        queue.Complete();

        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(job));

        // The completed channel still drains what was enqueued before Complete().
        var jobs = new List<RenderJob>();
        await foreach (var j in queue.ReadAllAsync())
            jobs.Add(j);
        Assert.Single(jobs);
    }
}