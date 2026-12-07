using AudioNovelify.Uno.Components;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;

var services = AppServices.Create();
AppServices.Current = services;
_ = Task.Run(services.Host.StartAsync);

try
{
    ReactorApp.Run<AudioNovelifyApp>(
        "AudioNovelify",
        width: 1280,
        height: 840,
        configure: _ => StudioTheme.InstallTheme());
}
finally
{
    services.DisposeAsync().AsTask().GetAwaiter().GetResult();
}
