using AudioNovelify.Distribution;

namespace AudioNovelify.ExportKit.Tasks;

/// <summary>
/// Podcast publish-pack task (target <see cref="ExportTarget.Podcast"/>): delegates
/// to <see cref="PublishPackOrchestrator"/> running an <see cref="IExportProfile"/>
/// (typically <see cref="PodcastProfile"/>) into the layout-resolved pack folder.
/// Both are Distribution public APIs; the task adds only ordering and resume.
/// </summary>
/// <remarks>
/// Integration note: the caller must have written the episode metadata sidecar
/// ("<sourceAudio>.meta.json") next to the source wav before running this task —
/// PodcastProfile reads it. The pack folder is the layout's publish\podcast path.
/// </remarks>
public sealed class PodcastPackTask : IExportTask
{
    private readonly IExportProfile _profile;
    private readonly string _sourceAudioPath;

    public PodcastPackTask(
        string outputFolder,
        IExportProfile profile,
        string sourceAudioPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFolder);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceAudioPath);

        OutputPath = outputFolder;
        _profile = profile;
        _sourceAudioPath = sourceAudioPath;
    }

    public string Id => "podcast-pack";
    public string Description => "Build podcast publish pack (MP3 + feed + notes)";
    public string OutputPath { get; }
    public bool OutputIsDirectory => true;

    /// <summary>Minimum files for the pack to count as complete on resume (mp3 + feed + notes).</summary>
    public long MinimumValidBytes => 3; // directories: valid when >= 3 entries (see orchestrator)

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var orchestrator = new PublishPackOrchestrator();
        var context = new ExportContext(_sourceAudioPath, OutputPath);
        var result = await orchestrator.RunAsync(_profile, context, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            var failed = result.Manifest.Steps.FirstOrDefault(s => !s.Ok);
            throw new InvalidOperationException(
                $"Podcast pack failed at step '{failed?.StepId ?? "?"}': {failed?.Error ?? "unknown"}.");
        }
    }
}