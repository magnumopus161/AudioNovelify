using AudioNovelify.Infrastructure;

namespace AudioNovelify.UI.ViewModels;

public static class EditorViewModel
{
    public static string DisplayLine(ScriptRow r) =>
        $"[{r.Id}] {r.Speaker} ({r.Emotion}) {r.Text} — {r.Status}";

    public static string StatusText(string status) =>
        status == "error" ? "needs attention" : status;
}
