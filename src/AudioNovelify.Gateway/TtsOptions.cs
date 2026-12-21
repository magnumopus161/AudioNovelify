using AudioNovelify.Core;

namespace AudioNovelify.Gateway;

// TakeSeed: optional explicit per-render seed; null lets the render path derive
// a deterministic seed from the chunk content (EmotionProsodyMapper.ComputeSeedHint).
// EmotionPresets: optional cast-pack per-emotion instruct presets (F5 overrides).
public sealed record TtsOptions(
    string Mode,
    string Device,
    string Language,
    string Voice,
    int? Seed,
    string ReferenceWavPath = "",
    int? TakeSeed = null,
    IReadOnlyList<EmotionProsodyPreset>? EmotionPresets = null);
