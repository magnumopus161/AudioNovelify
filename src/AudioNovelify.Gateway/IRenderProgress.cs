namespace AudioNovelify.Gateway;

public interface IRenderProgress
{
    void Report(int chunkId, string status, int done, int total);
}
