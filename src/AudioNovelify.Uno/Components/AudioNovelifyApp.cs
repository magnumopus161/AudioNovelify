using AudioNovelify.Infrastructure;
using AudioNovelify.Uno.PowerUser;
using AudioNovelify.Uno.PowerUser.UI;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class AudioNovelifyApp : Component
{
    private static readonly (string Label, string Icon, string Tag)[] GlobalNavItems =
    [
        ("Dataset", "Library", "dataset"),
        ("Training", "Play", "training"),
        ("Setup", "Setting", "setup"),
        ("Logs", "List", "logs"),
        ("Getting started", "Help", "welcome"),
    ];

    public override Element Render()
    {
        var services = AppServices.Current;
        var (selectedTag, setSelectedTag) = UseState(OnboardingComponent.StartTag(services));
        var (ttsStatus, setTtsStatus) = UseState(services.Host.TtsStatus);
        var (isDark, setIsDark) = UseState(true);
        var (pendingCreateProject, setPendingCreateProject) = UseState(false);

        var (projects, setProjects) = UseState<IReadOnlyList<ProjectSummary>>(Array.Empty<ProjectSummary>());
        var (activeProjectId, setActiveProjectId) = UseState(services.Config.ActiveProjectId);
        var (activeProject, setActiveProject) = UseState<ProjectRow?>(null);
        var (refreshTick, setRefreshTick) = UseState(0);
        var refreshRef = UseRef(0);

        // Command palette + shortcuts. The controller lives as long as the shell.
        var powerUserRef = UseRef<PowerUserController?>(null);
        var powerUser = powerUserRef.Current ??= new PowerUserController();
        var (_, setPaletteTick) = UseState(0);
        var paletteTickRef = UseRef(0);
        var (showShortcuts, setShowShortcuts) = UseState(false);
        var isDarkRef = UseRef(true);
        isDarkRef.Current = isDark;
        var keysAttachedRef = UseRef(false);

        void RerenderPalette() => setPaletteTick(++paletteTickRef.Current);

        UseEffect(() =>
        {
            powerUser.StateChanged += RerenderPalette;
            PowerUserCommands.Register(
                powerUser,
                navigate: tag => setSelectedTag(tag),
                createProject: () =>
                {
                    setPendingCreateProject(true);
                    setSelectedTag("projects");
                },
                toggleTheme: () => setIsDark(!isDarkRef.Current),
                showShortcuts: () => setShowShortcuts(true),
                save: () => _ = services.SaveConfigAsync());
            return () => powerUser.StateChanged -= RerenderPalette;
        }, []);

        UseEffect(() =>
        {
            void OnStatusChanged(string status) => setTtsStatus(status);
            services.Host.TtsStatusChanged += OnStatusChanged;
            setTtsStatus(services.Host.TtsStatus);
            return () => services.Host.TtsStatusChanged -= OnStatusChanged;
        }, []);

        UseEffect(() =>
        {
            var disposed = false;

            async Task LoadWorkspaceAsync()
            {
                try
                {
                    var list = await services.Projects.ListSummariesAsync();
                    int? resolvedId = activeProjectId;
                    if (resolvedId is null || !list.Any(p => p.Id == resolvedId.Value))
                    {
                        if (services.Config.ActiveProjectId is int cfgId && list.Any(p => p.Id == cfgId))
                            resolvedId = cfgId;
                        else
                            resolvedId = list.FirstOrDefault()?.Id;
                    }

                    ProjectRow? loaded = resolvedId is int pid
                        ? await services.Projects.GetProjectAsync(pid)
                        : null;

                    if (resolvedId is int ensureId)
                        services.EnsureProjectDirs(ensureId);

                    if (services.Config.ActiveProjectId != resolvedId)
                    {
                        services.Config.ActiveProjectId = resolvedId;
                        try
                        {
                            await services.Config.SaveAsync();
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Trace.TraceWarning($"Failed to persist active project: {ex.Message}");
                        }
                    }

                    if (disposed)
                        return;

                    setProjects(list);
                    if (resolvedId != activeProjectId)
                        setActiveProjectId(resolvedId);
                    setActiveProject(loaded);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning($"Failed to load workspace projects: {ex.Message}");
                }
            }

            _ = LoadWorkspaceAsync();
            return () => disposed = true;
        }, [activeProjectId ?? -1, refreshTick]);

        void SelectProject(int id)
        {
            services.EnsureProjectDirs(id);
            if (services.Config.ActiveProjectId != id)
            {
                services.Config.ActiveProjectId = id;
                _ = services.Config.SaveAsync();
            }
            setActiveProjectId(id);
        }

        void RefreshProjects()
        {
            refreshRef.Current++;
            setRefreshTick(refreshRef.Current);
        }

        void OpenCreateProject()
        {
            setPendingCreateProject(true);
            setSelectedTag("projects");
        }

        void ConsumeCreateProject() => setPendingCreateProject(false);

        var isSwitchingProject = activeProjectId is int expectedProjectId
            && activeProject?.Id != expectedProjectId;
        var syncedActiveProject = isSwitchingProject ? null : activeProject;

        var workspaceCtx = new ProjectWorkspaceContext(
            syncedActiveProject,
            projects,
            SelectProject,
            RefreshProjects,
            tag => setSelectedTag(tag),
            OpenCreateProject,
            pendingCreateProject,
            ConsumeCreateProject);

        Element ProjectScoped(string tag, Func<Element> factory) =>
            isSwitchingProject
                ? StudioUI.WorkspacePage(
                    "Loading project...",
                    "Switching active workspace...",
                    null,
                    null,
                    StudioUI.Panel(ProgressIndeterminate().Width(180)),
                    maxWidth: 480)
                : factory().WithKey($"{tag}-{syncedActiveProject?.Id}");

        Element content = selectedTag switch
        {
            "script" => ProjectScoped("script", () => Component<ScriptComponent>()),
            "voices" => ProjectScoped("voices", () => Component<VoicesComponent>()),
            "designer" => ProjectScoped("designer", () => Component<DesignerComponent>()),
            "editor" => ProjectScoped("editor", () => Component<EditorComponent>()),
            "result" => ProjectScoped("result", () => Component<ResultComponent>()),
            "episode" => ProjectScoped("episode", () => Component<EpisodeComponent>()),
            "player" => ProjectScoped("player", () => Component<PlayerComponent>()),
            "dashboard" => ProjectScoped("dashboard", () => Component<DashboardComponent>()),
            "timeline" => ProjectScoped("timeline", () => Component<TimelineComponent>()),
            "logs" => Component<LogsComponent>(),
            "dataset" => Component<DatasetComponent>(),
            "training" => Component<TrainingComponent>(),
            "setup" => Component<SetupComponent>(),
            "welcome" => Component<OnboardingComponent>(),
            "translate" => ProjectScoped("translate", () => Component<TranslateComponent>()),
            _ => Component<ProjectsComponent>(),
        };

        var projectNames = projects.Select(p => p.Name).ToArray();
        var selectedProjectIndex = activeProjectId is int currentId
            ? projects.ToList().FindIndex(p => p.Id == currentId)
            : -1;
        var activeSummary = syncedActiveProject is { } activeProj
            ? projects.FirstOrDefault(p => p.Id == activeProj.Id)
            : null;

        Element projectSelector = projects.Count > 0
            ? ComboBox(projectNames, selectedProjectIndex, idx =>
            {
                if (idx >= 0 && idx < projects.Count)
                    SelectProject(projects[idx].Id);
            }).StudioInput().HAlign(HorizontalAlignment.Stretch)
            : Button("Create First Project", OpenCreateProject).PrimaryButton().HAlign(HorizontalAlignment.Stretch);

        var projectNavItems = new (string Label, string Icon, string Tag, string? Badge)[]
        {
            ("Dashboard", "ViewAll", "dashboard", null),
            ("Script", "Document", "script", activeSummary is { ScriptCount: > 0 } ? activeSummary.ScriptCount.ToString() : null),
            ("Characters & Voices", "People", "voices", activeSummary is { CharacterCount: > 0 } ? activeSummary.CharacterCount.ToString() : null),
            ("Voice Designer", "Microphone", "designer", null),
            ("Translate", "Globe", "translate", null),
            ("Editor", "Edit", "editor", activeSummary is { ScriptCount: > 0 } ? $"{activeSummary.RenderedCount}/{activeSummary.ScriptCount}" : null),
            ("Timeline", "Clock", "timeline", null),
            ("Result", "Save", "result", null),
            ("Episode", "Play", "episode", null),
            ("Player", "Audio", "player", null),
        };

        var scopeCardChildren = new List<Element>
        {
            StudioUI.Columns(6,
                (GridSize.Star(1), StudioUI.FieldLabel("PROJECT WORKSPACE").VAlign(VerticalAlignment.Center)),
                (GridSize.Auto, Button("+ New", OpenCreateProject).AutomationName("New project").AutomationId("nav-new-project").GhostButton().Padding(8, 3))),
            projectSelector,
        };
        if (activeSummary is not null)
        {
            scopeCardChildren.Add(
                StudioUI.MicroText($"{activeSummary.ScriptCount} chunks · {activeSummary.CharacterCount} chars · {activeSummary.RenderedCount} rendered")
                    .Padding(2, 0));
        }
        scopeCardChildren.Add(StudioUI.Divider());
        foreach (var (label, icon, tag, badge) in projectNavItems)
        {
            var capturedTag = tag;
            scopeCardChildren.Add(StudioUI.NavItemButton(
                label,
                capturedTag,
                icon,
                selectedTag == capturedTag,
                () => setSelectedTag(capturedTag),
                badge));
        }

        var activeProjectScopeCard = Border(VStack(6, scopeCardChildren.ToArray()))
            .Background(StudioTheme.SurfaceElevated)
            .WithBorder(syncedActiveProject is not null ? StudioTheme.Accent : StudioTheme.Border, 1)
            .CornerRadius(10)
            .Padding(8);

        var navElements = new List<Element>
        {
            StudioUI.NavGroupLabel("Library"),
            StudioUI.NavItemButton(
                "Projects",
                "projects",
                "Folder",
                selectedTag == "projects",
                () => setSelectedTag("projects"),
                projects.Count > 0 ? projects.Count.ToString() : null),
            activeProjectScopeCard,
            StudioUI.NavGroupLabel("Global Tools & Settings"),
        };
        foreach (var (label, icon, tag) in GlobalNavItems)
        {
            var capturedTag = tag;
            navElements.Add(StudioUI.NavItemButton(
                label,
                capturedTag,
                icon,
                selectedTag == capturedTag,
                () => setSelectedTag(capturedTag)));
        }

        var ttsLower = ttsStatus.ToLowerInvariant();
        var ttsTone = ttsLower.Contains("ready")
            ? BadgeTone.Success
            : ttsLower.Contains("error") || ttsLower.Contains("unreachable") || ttsLower.Contains("fail") || ttsLower.Contains("offline")
                ? BadgeTone.Danger
                : BadgeTone.Warning;

        var sidebarHeader = VStack(0,
            HStack(10,
                Border(Icon("Audio").Foreground(StudioTheme.OnAccent))
                    .Background(StudioTheme.Accent)
                    .CornerRadius(8)
                    .Padding(7),
                VStack(1,
                    TextBlock("AudioNovelify").FontSize(16).SemiBold().Foreground(StudioTheme.TextPrimary),
                    StudioUI.MicroText("Audiobook Studio"))
            ).Padding(14, 16, 14, 14),
            StudioUI.Divider()
        );

        var sidebarNav = StudioUI.VScroll(
                VStack(6, navElements.ToArray()).Padding(10, 10))
            .Grid(row: 1);

        var sidebarFooter = VStack(0,
            StudioUI.Divider(),
            VStack(10,
                StudioUI.Columns(8,
                    (GridSize.Auto, StudioUI.StatusDot(ttsTone)),
                    (GridSize.Star(1), StudioUI.MicroText(ttsStatus))
                ),
                Button(isDark ? "Switch to Light" : "Switch to Dark", () => setIsDark(!isDark))
                    .SecondaryButton()
                    .HAlign(HorizontalAlignment.Stretch)
            ).Padding(14, 12)
        ).Grid(row: 2);

        var sidebar = Border(
                Grid(
                    columns: [GridSize.Star(1)],
                    rows: [GridSize.Auto, GridSize.Star(1), GridSize.Auto],
                    children: [sidebarHeader, sidebarNav, sidebarFooter]))
            .Background(StudioTheme.SidebarBg)
            .Grid(column: 0);

        var shell = Grid(
            columns: [GridSize.Px(260), GridSize.Px(1), GridSize.Star(1)],
            rows: [GridSize.Star(1)],
            children:
            [
                sidebar,
                StudioUI.VerticalDivider().Grid(column: 1),
                Border(content).Grid(column: 2),
            ]);

        var palette = new CommandPaletteComponent(powerUser, RerenderPalette);
        Element? overlay = palette.IsOpen
            ? palette.Build()
            : showShortcuts
                ? PowerUserCommands.ShortcutsDialog(powerUser, () => setShowShortcuts(false))
                : null;

        return StudioUI.WithModal(shell, overlay)
            .Background(StudioTheme.Bg)
            .RequestedTheme(isDark ? ElementTheme.Dark : ElementTheme.Light)
            .OnMountAdd(element => element.Loaded += (_, _) =>
            {
                // Window content sees keys wherever focus is; attach once.
                if (keysAttachedRef.Current || element.XamlRoot?.Content is not FrameworkElement root)
                    return;
                keysAttachedRef.Current = true;
                palette.AttachKeyHandler(root);
            })
            .Provide(AppContexts.Services, services)
            .Provide(AppContexts.Project, workspaceCtx);
    }
}
