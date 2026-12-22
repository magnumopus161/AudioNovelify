namespace AudioNovelify.Uno.PowerUser;

/// <summary>
/// Registers the default palette commands from the product brief. Handlers are
/// injected as delegates so this library stays UI-free; the Uno host supplies
/// real implementations during wiring (see integration-notes.md). Unwired
/// handlers degrade to a no-op so the palette can ship before every feature
/// thread (Voices, Result, Player...) lands.
/// </summary>
public static class DefaultCommands
{
    public sealed class Handlers
    {
        public Action? NavigateToProjects { get; init; }
        public Action? NavigateToDataset { get; init; }
        public Action? NavigateToTraining { get; init; }
        public Action? NavigateToSetup { get; init; }
        public Action? RunRenderPending { get; init; }
        public Action? ExportSrt { get; init; }
        public Action? ExportVideo { get; init; }
        public Action? MixBgm { get; init; }
        public Action? GenerateImages { get; init; }
        public Action? OpenPlayer { get; init; }
        public Action? CreateProjectFromTemplate { get; init; }
        public Action? SaveFlush { get; init; }
    }

    public static void RegisterAll(CommandRegistry registry, Handlers? handlers = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        handlers ??= new Handlers();

        void Nav(string id, string title, Action? action, params string[] keywords) =>
            registry.Register(new PaletteCommand(
                id, title, keywords, "Navigate",
                _ => { action?.Invoke(); return Task.CompletedTask; }));

        Nav("nav.projects", "Go to Projects", handlers.NavigateToProjects, "project", "home");
        Nav("nav.dataset", "Go to Dataset", handlers.NavigateToDataset, "book", "text", "import");
        Nav("nav.training", "Go to Training", handlers.NavigateToTraining, "train");
        Nav("nav.setup", "Go to Setup", handlers.NavigateToSetup, "settings", "config", "tts");

        registry.Register(new PaletteCommand(
            "render.run-pending", "Run render (pending rows)", ["render", "tts", "queue", "pending"], "Audio",
            _ => { handlers.RunRenderPending?.Invoke(); return Task.CompletedTask; }));

        registry.Register(new PaletteCommand(
            "export.srt", "Export SRT", ["srt", "subtitle", "export", "captions"], "Export",
            _ => { handlers.ExportSrt?.Invoke(); return Task.CompletedTask; }));

        registry.Register(new PaletteCommand(
            "export.video", "Export video", ["video", "export", "mp4", "ffmpeg"], "Export",
            _ => { handlers.ExportVideo?.Invoke(); return Task.CompletedTask; }));

        registry.Register(new PaletteCommand(
            "audio.mix-bgm", "Mix BGM", ["bgm", "music", "mix", "audio", "soundstage"], "Audio",
            _ => { handlers.MixBgm?.Invoke(); return Task.CompletedTask; }));

        registry.Register(new PaletteCommand(
            "images.generate", "Generate images", ["image", "images", "scene", "generate", "studio"], "Media",
            _ => { handlers.GenerateImages?.Invoke(); return Task.CompletedTask; }));

        registry.Register(new PaletteCommand(
            "player.open", "Open player", ["player", "play", "preview", "audio"], "Media",
            _ => { handlers.OpenPlayer?.Invoke(); return Task.CompletedTask; }));

        registry.Register(new PaletteCommand(
            "project.create-template", "Create project from template", ["project", "new", "template", "create"], "Project",
            _ => { handlers.CreateProjectFromTemplate?.Invoke(); return Task.CompletedTask; }));

        registry.Register(new PaletteCommand(
            "file.save", "Save / flush", ["save", "flush", "ctrl+s", "persist"], "General",
            _ => { handlers.SaveFlush?.Invoke(); return Task.CompletedTask; }));
    }
}