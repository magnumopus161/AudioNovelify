namespace AudioNovelify.Gateway;

public sealed record LoraTrainRequest(
    string Adapter,
    string Dataset,
    int Epochs,
    string Lr,
    int LoraR,
    int LoraAlpha);

public sealed record LoraStatus(string Status, double Progress, string? AdapterId);
public sealed record LoraModel(string AdapterId, string Name);
