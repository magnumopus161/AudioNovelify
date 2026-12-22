namespace AudioNovelify.ExportKit.Tasks;

/// <summary>
/// M4B audiobook task (target <see cref="ExportTarget.M4b"/>). The real producer
/// lives in AudioNovelify.Infrastructure.AudiobookExporter (static ToM4bAsync);
/// Infrastructure is NOT referenced here (it depends on EF/SQLite and is owned by
/// another workstream), so the task takes the producer as a delegate. Wiring:
/// <code>
/// new M4bExportTask(resolvedPath,
///     ct => AudiobookExporter.ToM4bAsync(sourceWav, resolvedPath, metadata, ct))
/// </code>
/// See integration-notes.md section 3.
/// </summary>
public sealed class M4bExportTask : IExportTask
{
    private readonly Func<CancellationToken, Task> _produce;

    public M4bExportTask(string outputPath, Func<CancellationToken, Task> produce)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(produce);
        OutputPath = outputPath;
        _produce = produce;
    }

    public string Id => "m4b-export";
    public string Description => "Build M4B audiobook package";
    public string OutputPath { get; }
    public bool OutputIsDirectory => false;
    public long MinimumValidBytes => 4096; // a valid M4B always carries header + metadata

    public Task RunAsync(CancellationToken cancellationToken) => _produce(cancellationToken);
}