namespace AudioNovelify.Gateway;

public static class PromptFiles
{
    public const string Separator = "---SEPARATOR---";

    public static (string System, string User) Load(string path)
    {
        var text = File.ReadAllText(path);
        var idx = text.IndexOf(Separator, StringComparison.Ordinal);
        if (idx < 0)
            return (text.Trim(), "");
        return (text[..idx].Trim(), text[(idx + Separator.Length)..].Trim());
    }
}
