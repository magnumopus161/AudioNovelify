using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor.Core;

namespace AudioNovelify.Uno.Components;

public static class AppContexts
{
    public static readonly Context<AppServices> Services = new(null!);
}
