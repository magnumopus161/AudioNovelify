using AudioNovelify.Gateway;

namespace AudioNovelify.UI;

public static class PromptService
{
    public static (string System, string User) Resolve(string path, string defaultSystem, string defaultUser) =>
        File.Exists(path) ? PromptFiles.Load(path) : (defaultSystem, defaultUser);
}
