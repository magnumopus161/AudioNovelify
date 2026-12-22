using AudioNovelify.Distribution;
using AudioNovelify.ExportKit.Tasks;
using Xunit;

namespace AudioNovelify.ExportKit.Tests;

public class BuiltinTaskTests : IDisposable
{
    private readonly string _dir;

    public BuiltinTaskTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "exportkit-tasks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task SrtExportTask_FixedText_WritesFile()
    {
        var path = Path.Combine(_dir, "sub", "ep.srt");
        var task = new SrtExportTask(path, "1\n00:00:01,000 --> 00:00:02,000\nHello\n");

        await task.RunAsync(CancellationToken.None);

        Assert.True(File.Exists(path));
        Assert.Contains("Hello", await File.ReadAllTextAsync(path));
        Assert.Equal("srt-export", task.Id);
    }

    [Fact]
    public async Task SrtExportTask_DelegateText_ProducesAndWrites()
    {
        var path = Path.Combine(_dir, "ep.srt");
        var task = new SrtExportTask(path, _ => Task.FromResult("srt-body"));

        await task.RunAsync(CancellationToken.None);

        Assert.Equal("srt-body", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task SrtExportTask_BlankText_Throws()
    {
        var path = Path.Combine(_dir, "ep.srt");
        var task = new SrtExportTask(path, _ => Task.FromResult("   "));

        await Assert.ThrowsAsync<ArgumentException>(() => task.RunAsync(CancellationToken.None));
    }

    [Fact]
    public void SrtExportTask_ThresholdRejectsStubFiles()
    {
        var task = new SrtExportTask(Path.Combine(_dir, "ep.srt"), "x");
        Assert.Equal(12, task.MinimumValidBytes);
        Assert.False(ExportOrchestrator.IsOutputValid(task));
        File.WriteAllText(task.OutputPath, "1\n00:00:01,000 --> 00:00:02,000\nHi");
        Assert.True(ExportOrchestrator.IsOutputValid(task));
    }

    [Fact]
    public async Task AudioMergeExportTask_RunsProducer_AndThresholdIsWavHeader()
    {
        var path = Path.Combine(_dir, "mixed.wav");
        var ran = false;
        var task = new AudioMergeExportTask(path, ct =>
        {
            ran = true;
            // "RIFF....WAVE" is only 12 bytes; MinimumValidBytes is 44 (a real
            // WAV header), so pad the stub to a plausible header size.
            return File.WriteAllTextAsync(path, "RIFF....WAVE" + new string('\0', 32), ct);
        }, isBgmMix: true);

        Assert.Equal("mix-export", task.Id);
        await task.RunAsync(CancellationToken.None);
        Assert.True(ran);
        Assert.True(ExportOrchestrator.IsOutputValid(task));

        var plain = new AudioMergeExportTask(Path.Combine(_dir, "merged.wav"), ct => Task.CompletedTask);
        Assert.Equal("audio-merge-export", plain.Id);
        Assert.Equal(44, plain.MinimumValidBytes);
    }

    [Fact]
    public async Task M4bExportTask_DelegatesToProducer()
    {
        var path = Path.Combine(_dir, "book.m4b");
        var task = new M4bExportTask(path, ct => File.WriteAllTextAsync(path, "ftypM4B payload", ct));

        Assert.Equal("m4b-export", task.Id);
        await task.RunAsync(CancellationToken.None);
        Assert.True(File.Exists(path));
        // The stub payload is below MinimumValidBytes (4096, a real M4B always
        // carries header + metadata); pad it so the validity check sees a
        // plausible-size artifact.
        File.AppendAllText(path, new string('x', 4096));
        Assert.True(ExportOrchestrator.IsOutputValid(task));
    }

    [Fact]
    public async Task PodcastPackTask_FailingProfile_ThrowsWithStepId()
    {
        var folder = Path.Combine(_dir, "podcast");
        var profile = new FailingProfile();
        var task = new PodcastPackTask(folder, profile, Path.Combine(_dir, "ep.wav"));

        Assert.True(task.OutputIsDirectory);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => task.RunAsync(CancellationToken.None));
        Assert.Contains("broken-step", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Minimal profile whose single step always fails.</summary>
    private sealed class FailingProfile : IExportProfile
    {
        public string Id => "failing";
        public string DisplayName => "Failing";

        public IReadOnlyList<ExportStep> BuildPlan(ExportContext context) =>
        [
            new ExportStep("broken-step", "always fails",
                (_, _) => Task.FromResult(new ManifestStepResult("broken-step", false, Error: "nope"))),
        ];
    }
}