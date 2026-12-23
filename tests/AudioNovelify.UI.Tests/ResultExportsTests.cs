using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.UI.Tests;

public sealed class ResultExportsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("result-exports-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://feeds.mysite.org/x")]
    [InlineData("https://example.com/placeholder-feed")]
    public void FeedUrl_RejectsMissingOrPlaceholder(string url) =>
        Assert.False(PodcastFeedSettings.IsValid(url));

    [Fact]
    public void FeedUrl_IsPersisted()
    {
        Assert.Equal("", PodcastFeedSettings.Load(_dir));
        PodcastFeedSettings.Save(_dir, " https://feeds.mysite.org/novel ");
        Assert.Equal("https://feeds.mysite.org/novel", PodcastFeedSettings.Load(_dir));
    }

    [Fact]
    public async Task AtomicOutput_CancelKeepsPreviousFileAndRemovesPartial()
    {
        var path = Path.Combine(_dir, "a.mp4");
        File.WriteAllText(path, "old");
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AtomicOutput.ProduceAsync(path, tmp =>
        {
            File.WriteAllText(tmp, "half");
            cts.Cancel();
            return Task.CompletedTask;
        }, cts.Token));

        Assert.Equal("old", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_dir));
    }

    private ExportStepSpec Step(string id, List<string> ran, Action? body = null)
    {
        var path = Path.Combine(_dir, id + ".out");
        return new(id, id, path, _ =>
        {
            body?.Invoke();
            ran.Add(id);
            File.WriteAllText(path, id);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Run_ResumesAfterCancel_AndReRunsWhenInputsChange()
    {
        var state = Path.Combine(_dir, "state");
        var ran = new List<string>();
        using var cts = new CancellationTokenSource();
        var first = await ResumableExport.RunAsync(state, "v1",
            [Step("a", ran), Step("b", ran, () => { cts.Cancel(); cts.Token.ThrowIfCancellationRequested(); })],
            _ => { }, cts.Token);
        Assert.True(first.Cancelled);

        ran.Clear();
        var second = await ResumableExport.RunAsync(state, "v1", [Step("a", ran), Step("b", ran)], _ => { }, default);
        Assert.True(second.Succeeded);
        Assert.Equal(["b"], ran);

        ran.Clear();
        File.Delete(Path.Combine(_dir, "a.out"));
        await ResumableExport.RunAsync(state, "v1", [Step("a", ran), Step("b", ran)], _ => { }, default);
        Assert.Equal(["a"], ran);

        ran.Clear();
        await ResumableExport.RunAsync(state, "v2", [Step("a", ran), Step("b", ran)], _ => { }, default);
        Assert.Equal(["a", "b"], ran);
    }

    [Fact]
    public async Task Job_AllowsOnePerProject_AndCancels()
    {
        var job = ExportJob.For(-1);
        var run = job.RunAsync("Working...", async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return "done";
        });
        Assert.True(job.IsRunning);
        Assert.False(await job.RunAsync("Second", (_, _) => Task.FromResult("x")));

        job.Cancel();
        await run;

        Assert.False(job.IsRunning);
        Assert.Contains("canceled", job.Status);
    }
}
