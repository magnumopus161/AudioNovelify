using AudioNovelify.Uno.PowerUser;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

/// <summary>
/// The shell's palette catalog. Only commands the shell can actually perform are
/// registered: page-level actions (render, export, mix) are reached by navigating
/// to their page, so the palette never offers an entry that silently does nothing.
/// </summary>
internal static class PowerUserCommands
{
    private static readonly (string Tag, string Title, string[] Keywords)[] Pages =
    [
        ("projects", "Go to Projects", ["home"]),
        ("dashboard", "Go to Dashboard", ["status", "cost", "qa", "runs"]),
        ("script", "Go to Script", ["annotate", "text"]),
        ("voices", "Go to Characters & Voices", ["cast"]),
        ("designer", "Go to Voice Designer", []),
        ("editor", "Go to Editor", ["render", "tts", "pending", "takes"]),
        ("timeline", "Go to Timeline", ["scene", "preview", "strip"]),
        ("result", "Go to Result", ["export", "srt", "video", "bgm", "mix", "merge"]),
        ("episode", "Go to Episode", ["pipeline"]),
        ("player", "Open player", ["play", "audio"]),
        ("dataset", "Go to Dataset", ["import"]),
        ("training", "Go to Training", ["train"]),
        ("setup", "Go to Setup", ["settings", "config", "tts"]),
        ("logs", "Go to Logs", ["errors", "diagnostics"]),
    ];

    public static void Register(
        PowerUserController controller,
        Action<string> navigate,
        Action createProject,
        Action toggleTheme,
        Action showShortcuts,
        Action save)
    {
        var registry = controller.Registry;
        foreach (var (tag, title, keywords) in Pages)
            registry.Register($"nav.{tag}", title, () => navigate(tag), "Navigate", keywords);

        registry.Register("project.new", "New project", createProject, "Project", "create");
        registry.Register("view.theme", "Switch light / dark theme", toggleTheme, "View", "appearance");
        registry.Register("help.shortcuts", "Keyboard shortcuts", showShortcuts, "Help", "keys");
        registry.Register("file.save", "Save settings", save, "General", "flush", "ctrl+s");
        controller.Shortcuts.SetSurfaceHandlers(saveFlush: save);
    }

    /// <summary>Lists the app-wide keys (the ones this shell wires).</summary>
    public static Element ShortcutsDialog(PowerUserController controller, Action close)
    {
        var rows = controller.Shortcuts.Bindings
            .Where(b => b.Context == KeyboardContext.Global)
            .Select(b => (Element)HStack(12,
                StudioUI.Badge(b.Display).MinWidth(70),
                StudioUI.BodyText(b.Description)))
            .ToArray();

        return StudioUI.ModalOverlay(
            "Keyboard shortcuts",
            null,
            VStack(8, rows),
            Button("Close", close).SecondaryButton().HAlign(HorizontalAlignment.Right),
            close);
    }
}
