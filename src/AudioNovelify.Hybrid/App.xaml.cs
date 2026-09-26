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
        Directory.CreateDirectory(AppPaths.OverridableRoot);
        var host = IPlatformApplication.Current?.Services?.GetService<AppHost>();
        if (host is null)
        {
            Log("AppHost missing from DI - sidecar and render loop are disabled.");
            return;
        }
        _hostTask = Task.Run(async () =>
        {
            try
            {
                await host.StartAsync();
            }
            catch (Exception ex)
            {
                Log("Startup failed: " + ex);
            }
        });
    }

    private static void Log(string message) =>
        File.AppendAllText(AppPaths.StartupLog, message + Environment.NewLine);

    protected override void OnSleep()
    {
        base.OnSleep();
        var host = IPlatformApplication.Current?.Services?.GetService<AppHost>();
        if (host is not null)
            Task.Run(async () => await host.DisposeAsync());
    }
}
