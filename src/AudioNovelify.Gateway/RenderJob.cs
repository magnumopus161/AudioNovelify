namespace AudioNovelify.Gateway;

public sealed record RenderJob(IReadOnlyList<int> ChunkIds, TtsOptions Options);
