using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;
using WinUI = Microsoft.UI.Xaml.Controls;

namespace AudioNovelify.Uno.Components;

public sealed class AudioNovelifyApp : Component
{
    private static readonly (string Label, string Icon, string Tag)[] NavDefinitions =
    [
        ("Setup", "Setting", "setup"),
        ("Script", "Document", "script"),
        ("Voices", "Audio", "voices"),
        ("Voice Designer", "Microphone", "designer"),
        ("Editor", "Edit", "editor"),
        ("Result", "Save", "result"),
        ("Dataset", "Library", "dataset"),
        ("Training", "Play", "training"),
    ];

    public override Element Render()
    {
        var services = AppServices.Current;
        var (selectedTag, setSelectedTag) = UseState("setup");
        var (sidecarStatus, setSidecarStatus) = UseState(services.Host.SidecarStatus);
        var (isDark, setIsDark) = UseState(false);

        UseEffect(() =>
        {
            void OnStatusChanged(string status) => setSidecarStatus(status);
            services.Host.SidecarStatusChanged += OnStatusChanged;
            setSidecarStatus(services.Host.SidecarStatus);
            return () => services.Host.SidecarStatusChanged -= OnStatusChanged;
        }, []);

        var navItems = NavDefinitions
            .Select(n => NavItem(n.Label, icon: n.Icon, tag: n.Tag))
            .ToArray();

        Element content = selectedTag switch
        {
            "script" => Component<ScriptComponent>(),
            "voices" => Component<VoicesComponent>(),
            "designer" => Component<DesignerComponent>(),
            "editor" => Component<EditorComponent>(),
            "result" => Component<ResultComponent>(),
            "dataset" => Component<DatasetComponent>(),
            "training" => Component<TrainingComponent>(),
            _ => Component<SetupComponent>(),
        };

        return (NavigationView(navItems, content: content) with
        {
            SelectedTag = selectedTag,
            IsSettingsVisible = false,
            PaneDisplayMode = WinUI.NavigationViewPaneDisplayMode.Left,
            OpenPaneLength = 220,
            PaneHeader = Material3.TitleLarge("AudioNovelify").Padding(12, 8),
            PaneFooter = VStack(8,
                Button(isDark ? "Light Theme" : "Dark Theme", () => setIsDark(!isDark)).MaterialOutlined(),
                Material3.Label(sidecarStatus)
            ).Padding(12, 8),
            OnItemInvoked = tag =>
            {
                if (!string.IsNullOrEmpty(tag))
                    setSelectedTag(tag);
            },
        })
        .Background(Material3.BackgroundBrush)
        .BackButtonVisible(false)
        .RequestedTheme(isDark ? ElementTheme.Dark : ElementTheme.Light)
        .Provide(AppContexts.Services, services);
    }
}
