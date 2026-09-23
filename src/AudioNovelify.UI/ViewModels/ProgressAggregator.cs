namespace AudioNovelify.UI.ViewModels;

public static class ProgressAggregator
{
    public static int Percent(int done, int total) =>
        total <= 0 ? 0 : (int)Math.Round(done * 100.0 / total);
}
