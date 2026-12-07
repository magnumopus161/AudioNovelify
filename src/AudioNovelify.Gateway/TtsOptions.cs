namespace AudioNovelify.Gateway;

public sealed record TtsOptions(
    string Mode,
    string Device,
    string Language,
    string Voice,
    int? Seed,
    string ReferenceWavPath = "");
