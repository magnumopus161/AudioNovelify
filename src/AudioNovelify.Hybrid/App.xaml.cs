using AudioNovelify.Gateway;
using AudioNovelify.Hosting;

namespace AudioNovelify.Hybrid;

public partial class App : Application
{
    private Task? _hostTask;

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
        if (host is null) return;
        _hostTask = Task.Run(async () =>
        {
            try
            {
                await host.StartAsync();
            }
            catch (Exception ex)
            {
                File.AppendAllText(AppPaths.StartupLog, "Startup failed: " + ex + Environment.NewLine);
            }
        });
    }

    protected override void OnSleep()
    {
        base.OnSleep();
        var host = IPlatformApplication.Current?.Services?.GetService<AppHost>();
        if (host is not null)
            Task.Run(async () => await host.DisposeAsync());
    }
}
