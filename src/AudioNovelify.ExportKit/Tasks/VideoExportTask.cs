using AudioNovelify.VisualExport;

namespace AudioNovelify.ExportKit.Tasks;

/// <summary>
/// Video export task (target <see cref="ExportTarget.Video"/>): delegates to
/// <see cref="VideoExportService"/> (VisualExport public API) to render the MP4
/// slideshow from scenes + merged audio into the layout-resolved path.
/// The task owns no ffmpeg logic of its own.
/// </summary>
/// <remarks>
/// Integration note: the caller supplies <see cref="SceneInput"/>s (ResultComponent
/// already builds them from rendered clips via OutputPlan) and a <see cref="FfmpegRunner"/>
/// from its own wiring. Scene construction is deliberately NOT done here — ExportKit
/// does not know about chunk wavs, cue timing or image selection.
/// </remarks>
public sealed class VideoExportTask : IExportTask
{
    private readonly VideoExportService _service;
    private readonly IReadOnlyList<SceneInput> _scenes;
    private readonly string _mergedAudioWav;
    private readonly VideoExportOptions? _options;

    public VideoExportTask(
        string outputPath,
        FfmpegRunner runner,
        IReadOnlyList<SceneInput> scenes,
        string mergedAudioWav,
        IFfmpegLocator? locator = null,
        VideoExportOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(scenes);
        ArgumentException.ThrowIfNullOrWhiteSpace(mergedAudioWav);

        OutputPath = outputPath;
        _service = new VideoExportService(runner, locator);
        _scenes = scenes;
        _mergedAudioWav = mergedAudioWav;
        _options = options;
    }

    public string Id => "video-export";
    public string Description => "Render MP4 slideshow video";
    public string OutputPath { get; }
    public bool OutputIsDirectory => false;
    public long MinimumValidBytes => 1024; // an MP4 under 1 KB is never a real render

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var request = new VideoExportRequest(
            Scenes: _scenes,
            MergedAudioWav: _mergedAudioWav,
            OutputVideoPath: OutputPath,
            Options: _options);

        var result = await _service.ExportAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.Run.ExitCode != 0)
            throw new InvalidOperationException(
                $"ffmpeg exited {result.Run.ExitCode}: {result.Run.StdErr}");
    }
}