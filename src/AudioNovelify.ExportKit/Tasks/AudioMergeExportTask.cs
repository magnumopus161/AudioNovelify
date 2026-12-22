namespace AudioNovelify.ExportKit.Tasks;

/// <summary>
/// Seam for the TTS-merge and mix exports (targets <see cref="ExportTarget.AudioOnly"/>
/// and <see cref="ExportTarget.AudioWithBgm"/>). The real producers live outside
/// ExportKit: Infrastructure.AudioMerger.CombineWithPauses (plain merge) and
/// SoundStage.AudioMixer.Mix (BGM ducked mix). Neither is referenced here —
/// AudioMerger lives in Infrastructure (EF-coupled workstream) and AudioMixer in
/// SoundStage (sibling workstream) — so the task takes a producer delegate.
/// Wiring examples in integration-notes.md section 2.
/// </summary>
public sealed class AudioMergeExportTask : IExportTask
{
    private readonly Func<CancellationToken, Task> _produce;
    private readonly bool _isBgmMix;

    public AudioMergeExportTask(
        string outputPath,
        Func<CancellationToken, Task> produce,
        bool isBgmMix = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(produce);

        OutputPath = outputPath;
        _produce = produce;
        _isBgmMix = isBgmMix;
    }

    public string Id => _isBgmMix ? "mix-export" : "audio-merge-export";
    public string Description => _isBgmMix
        ? "Mix narration + music bed (SoundStage AudioMixer)"
        : "Merge chunk wavs into one narration wav";
    public string OutputPath { get; }
    public bool OutputIsDirectory => false;

    /// <summary>Any real episode wav is far larger than this; catches truncated writes.</summary>
    public long MinimumValidBytes => 44; // WAV header is exactly 44 bytes

    public Task RunAsync(CancellationToken cancellationToken) => _produce(cancellationToken);
}