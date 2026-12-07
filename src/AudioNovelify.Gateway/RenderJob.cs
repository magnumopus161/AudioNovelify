using AudioNovelify.Core;

namespace AudioNovelify.Gateway;

public sealed record RenderJob(
    IReadOnlyList<int> ChunkIds,
    TtsOptions Options,
    int? ProjectId = null,
    string? WavDir = null,
    IReadOnlyList<CharacterVoiceProfile>? Characters = null);
