namespace AudioNovelify.Gateway;

public sealed record DatasetSample(string Text, string Emotion, string? AudioFile);
public sealed record DatasetProject(string Name, string Description, long GlobalSeed, List<DatasetSample> Rows);
