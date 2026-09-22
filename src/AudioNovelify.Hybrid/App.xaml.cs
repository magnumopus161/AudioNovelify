using AudioNovelify.Hybrid.Services;

namespace AudioNovelify.Hybrid;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
    }

    protected override Window CreateWindow(IActivationState? activationState) =>
        new Window(new MainPage());

    protected override void OnStart()
    {
        base.OnStart();
        var host = IPlatformApplication.Current?.Services?.GetService<AppHost>();
        if (host is not null)
            Task.Run(host.StartAsync);
    }

    protected override void OnSleep()
    {
        base.OnSleep();
        var host = IPlatformApplication.Current?.Services?.GetService<AppHost>();
        if (host is not null)
            Task.Run(async () => await host.DisposeAsync());
    }
}
