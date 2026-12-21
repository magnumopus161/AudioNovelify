namespace AudioNovelify.VisualExport;

/// <summary>Options for a full export run.</summary>
public sealed record VideoExportRequest(
    IReadOnlyList<SceneInput> Scenes,
    string MergedAudioWav,
    string OutputVideoPath,
    /// <summary>Directory for the concat list sidecar; defaults to the output's directory.</summary>
    string? WorkDirectory = null,
    VideoExportOptions? Options = null);

public sealed record VideoExportResult(
    IReadOnlyList<SceneSegment> Segments,
    string ConcatListPath,
    string[] Argv,
    FfmpegRunResult Run);

/// <summary>
/// Facade: plan -> concat list -> argv -> run. The only IO this class does is writing
/// the concat sidecar file; process execution is delegated to an injected
/// <see cref="FfmpegRunner"/> so tests can substitute a fake.
/// </summary>
public sealed class VideoExportService(FfmpegRunner runner, IFfmpegLocator? locator = null)
{
    public async Task<VideoExportResult> ExportAsync(
        VideoExportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var segments = SceneTimelineBuilder.Build(request.Scenes);
        if (segments.Count == 0)
            throw new InvalidOperationException("No scenes to export.");

        var workDir = request.WorkDirectory ?? Path.GetDirectoryName(Path.GetFullPath(request.OutputVideoPath))
            ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(workDir);
        var concatPath = Path.Combine(workDir,
            Path.GetFileNameWithoutExtension(request.OutputVideoPath) + ".concat.txt");
        await File.WriteAllTextAsync(concatPath, SceneTimelineBuilder.BuildConcatFileContent(segments), cancellationToken)
            .ConfigureAwait(false);

        var options = request.Options ?? new VideoExportOptions(request.OutputVideoPath);
        var argv = FfmpegCommandBuilder.BuildSlideshowCommand(segments, request.MergedAudioWav, concatPath, options, locator);

        var result = await runner.RunAsync(argv, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new VideoExportResult(segments, concatPath, argv, result);
    }
}