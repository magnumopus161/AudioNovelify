namespace AudioNovelify.UI;

public static class StoragePaths
{
    public static string DefaultDataDir(string subfolder) =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioNovelify",
            subfolder);

    public static string ProjectRootDir(string projectsRoot, int projectId) =>
        Path.Combine(projectsRoot, $"project_{projectId}");

    public static string ProjectWavDir(string projectsRoot, int projectId) =>
        Path.Combine(ProjectRootDir(projectsRoot, projectId), "wav");

    public static string ProjectVoicesDir(string projectsRoot, int projectId) =>
        Path.Combine(ProjectRootDir(projectsRoot, projectId), "voices");

    public static string ProjectExportsDir(string projectsRoot, int projectId) =>
        Path.Combine(ProjectRootDir(projectsRoot, projectId), "exports");

    public static string SanitizeFileName(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
            return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }
}
