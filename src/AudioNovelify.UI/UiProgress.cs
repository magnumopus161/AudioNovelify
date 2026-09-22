using AudioNovelify.Gateway;

namespace AudioNovelify.UI;

public sealed class UiProgress : IRenderProgress
{
    public event Action<int, string, int, int>? Changed;

    public void Report(int chunkId, string status, int done, int total) =>
        Changed?.Invoke(chunkId, status, done, total);
}
