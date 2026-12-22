namespace AudioNovelify.ExportKit;

/// <summary>Outcome of one <see cref="IExportTask"/> execution.</summary>
public enum ExportTaskStatus
{
    /// <summary>The task ran and produced its output.</summary>
    Completed,

    /// <summary>Skipped because the output already exists and is valid (resume path).</summary>
    Skipped,

    /// <summary>The task threw; the error message is recorded.</summary>
    Failed,

    /// <summary>The run was cancelled before or during the task.</summary>
    Cancelled,
}

/// <summary>What one task reports back after a run attempt.</summary>
/// <param name="TaskId">Task id (usually <see cref="IExportTask.Id"/>).</param>
/// <param name="Status">How the run ended.</param>
/// <param name="OutputPath">Resolved output path the task targeted.</param>
/// <param name="Error">Failure detail when <see cref="ExportTaskStatus.Failed"/>.</param>
/// <param name="OutputBytes">Size of the output file after the attempt (0 for directories/unknown).</param>
public sealed record ExportTaskResult(
    string TaskId,
    ExportTaskStatus Status,
    string OutputPath,
    string? Error = null,
    long OutputBytes = 0);

/// <summary>
/// One unit of export work. Implementations are injected by the wiring layer
/// (TTS-merge, mix, video, SRT, M4B, podcast); ExportKit only orders them,
/// skips valid outputs and collects results. A task owns all of its own IO.
/// </summary>
public interface IExportTask
{
    /// <summary>Stable machine id, used in results and logs (e.g. "mix-export").</summary>
    string Id { get; }

    /// <summary>Human-readable description for the UI.</summary>
    string Description { get; }

    /// <summary>The resolved path this task produces (file, or folder for pack tasks).</summary>
    string OutputPath { get; }

    /// <summary>True when the task's output is a folder (podcast pack, M4B package).</summary>
    bool OutputIsDirectory { get; }

    /// <summary>
    /// Minimum byte size for the output to count as valid on resume. Files at or
    /// above the threshold are considered complete; below it they are re-run.
    /// </summary>
    long MinimumValidBytes { get; }

    /// <summary>Produces the output. Called only when the output is missing or invalid.</summary>
    Task RunAsync(CancellationToken cancellationToken);
}

/// <summary>Minimal built-in task: runs a producer delegate against a resolved path.</summary>
public sealed class DelegateExportTask : IExportTask
{
    private readonly Func<CancellationToken, Task> _run;

    public DelegateExportTask(
        string id,
        string description,
        string outputPath,
        Func<CancellationToken, Task> run,
        bool outputIsDirectory = false,
        long minimumValidBytes = 1)
    {
        Id = id;
        Description = description;
        OutputPath = outputPath;
        OutputIsDirectory = outputIsDirectory;
        MinimumValidBytes = Math.Max(1, minimumValidBytes);
        _run = run ?? throw new ArgumentNullException(nameof(run));
    }

    public string Id { get; }
    public string Description { get; }
    public string OutputPath { get; }
    public bool OutputIsDirectory { get; }
    public long MinimumValidBytes { get; }

    public Task RunAsync(CancellationToken cancellationToken) => _run(cancellationToken);
}