using AudioNovelify.Gateway;
using AudioNovelify.Hosting;
using AudioNovelify.UI;
using BlazorHybrid.TitleBarKit;
using Microsoft.Extensions.Logging;

namespace AudioNovelify.Hybrid;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseBlazorHybridTitleBar(options =>
            {
                options.HideNativeTitleBar = true;
                options.IsMinimizable = true;
                options.IsMaximizable = true;
                options.IsResizable = true;
                options.IsClosable = true;
            })
            .ConfigureFonts(fonts => { });

        var configStore = new ConfigurationStore();
        configStore.Load();

        builder.Services.AddMauiBlazorWebView();
        builder.Services.AddAudioNovelifyServices(
            configStore.ToAppConfig("http://127.0.0.1:4200", "python"));
#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        builder.Logging.AddDebug();
#endif
        return builder.Build();
    }
}
