namespace AudioNovelify.ExportKit;

/// <summary>Result of one <see cref="ExportOrchestrator"/> run.</summary>
/// <param name="Succeeded">True when every task Completed or was Skipped.</param>
/// <param name="Cancelled">True when the run was cancelled (a task never failed for that reason).</param>
/// <param name="Results">One entry per task, in run order.</param>
public sealed record ExportRunResult(bool Succeeded, bool Cancelled, IReadOnlyList<ExportTaskResult> Results);

/// <summary>
/// Runs a list of <see cref="IExportTask"/> sequentially with per-task status and
/// resume support: a task whose output already exists and is valid (file exists and
/// size &gt;= <see cref="IExportTask.MinimumValidBytes"/>, or a non-empty directory)
/// is Skipped instead of re-run. A failed task stops the run (later tasks may depend
/// on its output); cancellation stops it too. This is the seam ResultComponent and
/// EpisodeRunner should call instead of hand-rolling per-artifact logic.
/// </summary>
public sealed class ExportOrchestrator
{
    /// <summary>Raised for every task transition (started/completed/skipped/failed/cancelled).</summary>
    public event Action<ExportTaskResult>? TaskEvent;

    /// <summary>
    /// Runs the tasks in order. Always returns an <see cref="ExportRunResult"/> with one
    /// entry per task (tasks after the first failure/cancellation are recorded as
    /// Cancelled with no attempt made).
    /// </summary>
    public async Task<ExportRunResult> RunAsync(
        IReadOnlyList<IExportTask> tasks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        var results = new List<ExportTaskResult>(tasks.Count);
        var cancelled = false;
        var failed = false;

        foreach (var task in tasks)
        {
            ArgumentNullException.ThrowIfNull(task);

            if (cancelled || failed)
            {
                var pending = new ExportTaskResult(task.Id, ExportTaskStatus.Cancelled, task.OutputPath,
                    cancelled ? "Run cancelled before this task started." : "Previous task failed.");
                results.Add(pending);
                Raise(pending);
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                var preCancelled = new ExportTaskResult(task.Id, ExportTaskStatus.Cancelled, task.OutputPath,
                    "Run cancelled before this task started.");
                results.Add(preCancelled);
                Raise(preCancelled);
                continue;
            }

            // Resume: skip when the output already exists and looks complete.
            if (IsOutputValid(task.OutputPath, task.OutputIsDirectory, task.MinimumValidBytes))
            {
                var skipped = new ExportTaskResult(task.Id, ExportTaskStatus.Skipped, task.OutputPath,
                    OutputBytes: SafeSize(task));
                results.Add(skipped);
                Raise(skipped);
                continue;
            }

            ExportTaskResult result;
            try
            {
                await task.RunAsync(cancellationToken).ConfigureAwait(false);
                result = new ExportTaskResult(
                    task.Id,
                    ExportTaskStatus.Completed,
                    task.OutputPath,
                    OutputBytes: SafeSize(task));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                result = new ExportTaskResult(task.Id, ExportTaskStatus.Cancelled, task.OutputPath,
                    "Cancelled during run.");
            }
            catch (Exception ex)
            {
                failed = true;
                result = new ExportTaskResult(task.Id, ExportTaskStatus.Failed, task.OutputPath, ex.Message);
            }

            results.Add(result);
            Raise(result);
        }

        var succeeded = results.All(r => r.Status is ExportTaskStatus.Completed or ExportTaskStatus.Skipped);
        return new ExportRunResult(succeeded, cancelled, results);
    }

    /// <summary>
    /// True when the output at <paramref name="path"/> exists and is valid:
    /// files must exist with size &gt;= <paramref name="minimumValidBytes"/>;
    /// directories count as valid when they exist and are non-empty
    /// (<paramref name="minimumValidBytes"/> is ignored for directories).
    /// </summary>
    public static bool IsOutputValid(string path, bool isDirectory, long minimumValidBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (isDirectory)
            return Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();

        return File.Exists(path) && new FileInfo(path).Length >= minimumValidBytes;
    }

    /// <summary>Convenience overload using a task's own output and threshold.</summary>
    public static bool IsOutputValid(IExportTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return IsOutputValid(task.OutputPath, task.OutputIsDirectory, task.MinimumValidBytes);
    }

    private static long SafeSize(IExportTask task)
    {
        try
        {
            if (task.OutputIsDirectory || !File.Exists(task.OutputPath))
                return 0;
            return new FileInfo(task.OutputPath).Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private void Raise(ExportTaskResult result) => TaskEvent?.Invoke(result);
}