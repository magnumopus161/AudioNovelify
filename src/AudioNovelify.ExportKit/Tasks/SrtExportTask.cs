namespace AudioNovelify.ExportKit.Tasks;

/// <summary>
/// Subtitle task (target <see cref="ExportTarget.Subtitles"/>). The real producer is
/// the SRT generation already used by the pipeline (Core.SrtWriter + the caption
/// text EpisodeRunner builds from ScriptRows/scene cues). Infrastructure/UI own the
/// caption data, so the task takes the SRT text (or a producer delegate) and only
/// owns writing it to the layout-resolved path.
/// </summary>
public sealed class SrtExportTask : IExportTask
{
    private readonly Func<CancellationToken, Task<string>>? _produceText;

    /// <summary>Builds a task that writes a fixed SRT string.</summary>
    public SrtExportTask(string outputPath, string srtText)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(srtText);
        OutputPath = outputPath;
        _produceText = null;
        _fixedText = srtText;
    }

    /// <summary>Builds a task whose SRT text is produced on demand (async data load).</summary>
    public SrtExportTask(string outputPath, Func<CancellationToken, Task<string>> produceText)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(produceText);
        OutputPath = outputPath;
        _produceText = produceText;
    }

    private string? _fixedText;

    public string Id => "srt-export";
    public string Description => "Write SRT subtitle sidecar";
    public string OutputPath { get; }
    public bool OutputIsDirectory => false;

    /// <summary>Header + one timestamp pair; anything shorter is not a real SRT.</summary>
    public long MinimumValidBytes => 12;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var text = _produceText is not null
            ? await _produceText(cancellationToken).ConfigureAwait(false)
            : _fixedText ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        Directory.CreateDirectory(Path.GetDirectoryName(OutputPath)!);
        await File.WriteAllTextAsync(OutputPath, text, cancellationToken).ConfigureAwait(false);
    }
}