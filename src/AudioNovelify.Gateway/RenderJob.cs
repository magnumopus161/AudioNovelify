using AudioNovelify.Core;

namespace AudioNovelify.Gateway;

public sealed record RenderJob(
    IReadOnlyList<int> ChunkIds,
    TtsOptions Options,
    int? ProjectId = null,
    string? WavDir = null,
    IReadOnlyList<CharacterVoiceProfile>? Characters = null,
    /// <summary>
    /// When set, the pipeline TTS stage awaits completion through this instead of enqueuing
    /// the job into the shared RenderQueue (test/direct-execution seam: the queue's consumer
    /// becomes the stage's worker pool).
    /// </summary>
    TaskCompletionSource<bool>? Completion = null,
    /// <summary>The enqueuer's own cancel signal, on top of <see cref="RenderQueue.Cancel"/>.</summary>
    CancellationToken Cancellation = default);
