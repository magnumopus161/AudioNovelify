using System.Collections.Concurrent;
using AudioNovelify.ExportKit;

namespace AudioNovelify.Uno.Services;

/// <summary>Per-project podcast feed URL, stored beside the project's other data.</summary>
public static class PodcastFeedSettings
{
    private const string FileName = "podcast-feed-url.txt";

    /// <summary>True for an absolute http(s) URL that is not a documentation placeholder.</summary>
    public static bool IsValid(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.Host != "example.com"
        && !uri.Host.EndsWith(".example.com", StringComparison.OrdinalIgnoreCase);

    public static string Load(string projectRootDir)
    {
        var path = Path.Combine(projectRootDir, FileName);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
    }

    public static void Save(string projectRootDir, string url)
    {
        Directory.CreateDirectory(projectRootDir);
        File.WriteAllText(Path.Combine(projectRootDir, FileName), url.Trim());
    }
}

/// <summary>
/// Writes an output through a sibling ".partial" file so a cancelled or failed
/// export never leaves a truncated file where a finished one is expected.
/// </summary>
public static class AtomicOutput
{
    public static async Task ProduceAsync(string finalPath, Func<string, Task> produce, CancellationToken ct)
    {
        // Keep the real extension last: ffmpeg picks the container from it.
        var partial = Path.Combine(
            Path.GetDirectoryName(finalPath)!,
            Path.GetFileNameWithoutExtension(finalPath) + ".partial" + Path.GetExtension(finalPath));
        try
        {
            ct.ThrowIfCancellationRequested();
            await produce(partial);
            ct.ThrowIfCancellationRequested();
            File.Move(partial, finalPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(partial))
                File.Delete(partial);
        }
    }
}

/// <summary>One "Export all" step. <see cref="Produce"/> must write <see cref="OutputPath"/> atomically.</summary>
public sealed record ExportStepSpec(string Id, string Label, string OutputPath, Func<CancellationToken, Task> Produce);

/// <summary>
/// Runs steps through ExportKit's orchestrator with resume that respects input
/// changes: a step is skipped only when it finished for the same fingerprint and
/// its output still exists. The orchestrator checks a marker file, not the output,
/// so outputs from older inputs are rebuilt instead of skipped.
/// </summary>
public static class ResumableExport
{
    public static Task<ExportRunResult> RunAsync(
        string stateDir,
        string fingerprint,
        IReadOnlyList<ExportStepSpec> steps,
        Action<string> progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(stateDir);
        var tasks = new List<IExportTask>(steps.Count);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var position = $"Export all {i + 1}/{steps.Count}: {step.Label}...";
            var marker = Path.Combine(stateDir, step.Id + ".done");
            if (File.Exists(marker) && (File.ReadAllText(marker) != fingerprint || !File.Exists(step.OutputPath)))
                File.Delete(marker);

            tasks.Add(new DelegateExportTask(step.Id, step.Label, marker, async token =>
            {
                progress(position);
                await step.Produce(token);
                await File.WriteAllTextAsync(marker, fingerprint, token);
            }));
        }

        return new ExportOrchestrator().RunAsync(tasks, ct);
    }
}

/// <summary>
/// The one running export of a project. Lives outside the component so progress
/// and Cancel survive navigating away from the Result page and back.
/// </summary>
public sealed class ExportJob
{
    private static readonly ConcurrentDictionary<int, ExportJob> Jobs = new();
    private CancellationTokenSource? _cts;

    public static ExportJob For(int projectId) => Jobs.GetOrAdd(projectId, _ => new ExportJob());

    public bool IsRunning => _cts is not null;
    public string Status { get; private set; } = string.Empty;
    public event Action? Changed;

    public void Cancel()
    {
        if (_cts is not { } cts)
            return;
        Report("Cancelling...");
        cts.Cancel();
    }

    /// <summary>Updates the status line while the job runs.</summary>
    public void ReportProgress(string status)
    {
        if (_cts is { IsCancellationRequested: false })
            Report(status);
    }

    /// <summary>
    /// Runs <paramref name="work"/>; its return value becomes the final status.
    /// Returns false without running when an export is already in progress.
    /// </summary>
    public async Task<bool> RunAsync(
        string busyStatus,
        Func<Action<string>, CancellationToken, Task<string>> work,
        Action<Exception>? onError = null,
        string errorPrefix = "Export failed")
    {
        if (_cts is not null)
            return false;

        using var cts = new CancellationTokenSource();
        _cts = cts;
        Report(busyStatus);
        string final;
        try
        {
            final = await work(ReportProgress, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            final = "Export canceled.";
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
            final = $"{errorPrefix}: {ex.Message}";
        }

        _cts = null;
        Report(final);
        return true;
    }

    private void Report(string status)
    {
        Status = status;
        Changed?.Invoke();
    }
}
