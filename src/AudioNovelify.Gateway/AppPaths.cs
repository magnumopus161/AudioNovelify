namespace AudioNovelify.Gateway;

public static class AppPaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioNovelify");

    public static string OverridableRoot { get; set; } = Root;

    public static string WavDir => Path.Combine(OverridableRoot, "wav");
    public static string DesignedVoiceDir => Path.Combine(OverridableRoot, "designed_voices");
    public static string DbPath => Path.Combine(OverridableRoot, "novel.db");
    public static string ConfigPath => Path.Combine(OverridableRoot, "config.json");
    public static string StartupLog => Path.Combine(OverridableRoot, "startup.log");
}
