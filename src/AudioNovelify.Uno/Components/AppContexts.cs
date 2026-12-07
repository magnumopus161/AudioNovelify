using AudioNovelify.Infrastructure;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor.Core;

namespace AudioNovelify.Uno.Components;

public sealed record ProjectWorkspaceContext(
    ProjectRow? ActiveProject,
    IReadOnlyList<ProjectSummary> Projects,
    Action<int> SelectProject,
    Action RefreshProjects,
    Action<string> NavigateTo,
    Action OpenCreateProject,
    bool PendingCreateProject,
    Action ConsumeCreateProject);

public static class AppContexts
{
    public static readonly Context<AppServices> Services = new(null!);
    public static readonly Context<ProjectWorkspaceContext> Project = new(null!);
}
